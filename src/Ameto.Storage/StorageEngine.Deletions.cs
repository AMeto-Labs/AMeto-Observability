using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Storage;

/// <summary>What one pass over the deletions did.</summary>
/// <param name="RewrittenFiles">Files written again without the events of a deletion, or removed with all their events.</param>
/// <param name="RemovedEvents">The events that went with them.</param>
/// <param name="LeftFiles">Files that could not be written again, found so in this pass.</param>
/// <param name="PutOffFiles">Files left for the next pass: a merge kept the store, or the file could not be taken just now.</param>
/// <param name="Finished">Deletions that ended in this pass.</param>
public readonly record struct LogDeletionPassResult(int RewrittenFiles, long RemovedEvents, int LeftFiles, int PutOffFiles, int Finished);

/// <summary>A preview's hold cannot become a deletion: the message is what whoever asked is told.</summary>
public sealed class LogDeletionRefusedException(string message) : Exception(message);

public sealed partial class StorageEngine
{
    // ── Deleting events by a filter ──────────────────────────────────────────
    //
    // A deletion is a veil and the files it holds. The veil is the filter in its range, made by the
    // query layer; the files are the ones that held a match when the deletion was shown to whoever
    // asked for it. From the moment it is confirmed a reader of a held file is not shown what the
    // veil hides, and a pass writes each held file again without those rows, through the merge's
    // own commit (MergeSourcesAsync with a drop) — the veil is the drop, so what goes is what was
    // hidden. A held file is nobody else's to write again: no merge takes it and the terms of
    // services leave it for later, or its rows would move to a file nothing holds and be shown.
    // Whole-file removal — a term, the disk limit — takes a held file like any other: its events
    // are gone either way.
    //
    // Events that arrive after the deletion was shown are not in a held file and are not touched,
    // whatever they match.

    /// <summary>The deletions' records, or null: an engine nothing deletes from by a filter (most tests).</summary>
    public LogDeletionStore? DeletionStore { get; init; }

    /// <summary>
    /// Makes a deletion's veil from its filter again after a restart; the query layer's, set when
    /// the engine is composed. Without one a deletion that was not finished cannot go on.
    /// </summary>
    public IEventVeilCompiler? VeilCompiler { get; set; }

    /// <summary>How long a rewrite for a deletion waits for a merge to let go of the store.</summary>
    internal TimeSpan DeletionMergeWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What a pass leaves the store free for after each file it has written again, for whoever waits
    /// for it: as long as the pass for the terms of services does.
    /// </summary>
    internal TimeSpan DeletionPause = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a preview holds its files before a merge may have them back.</summary>
    internal TimeSpan PreviewHoldTime = TimeSpan.FromMinutes(15);

    /// <summary>How long a preview waits for the events the server still holds in memory to be in files.</summary>
    internal TimeSpan PreviewDrainWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a held file may be put off, pass after pass, before it is left as it is. A deletion
    /// that waited for one file for ever would keep every other from beginning.
    /// </summary>
    internal TimeSpan DeletionGiveUp = TimeSpan.FromHours(24);

    /// <summary>How long a read of the unfinished deletions that failed is not tried again.</summary>
    internal TimeSpan DeletionsRetry = TimeSpan.FromSeconds(30);

    /// <summary>How often it is said that they still cannot be read: no file is merged all that while.</summary>
    internal TimeSpan DeletionsUnreadWarnEvery = TimeSpan.FromHours(1);

    /// <summary>Test seam: runs once a rewrite for a deletion holds the merge gate, before it looks at its file.</summary>
    internal Action? _afterDeletionGate;

    /// <summary>Released when a deletion begins: the pass need not wait for its minute.</summary>
    internal readonly SemaphoreSlim DeletionBegun = new(0);

    /// <summary>
    /// The files one veil holds: a preview's while it is shown (not hidden yet — only kept from
    /// being merged, so that what is confirmed is what was shown), then its deletion's.
    /// </summary>
    internal sealed class RowHold(long token, EventVeil veil)
    {
        public readonly long      Token = token;
        public readonly EventVeil Veil  = veil;

        /// <summary>The deletion it became, or null while it is a preview's.</summary>
        public volatile LogDeletion? Deletion;

        /// <summary>For a preview: it has counted, and holds only the files with a match, each with its number.</summary>
        public volatile bool Counted;

        /// <summary>Whether readers are kept from what the veil hides of the files held: from the confirmation on.</summary>
        public volatile bool Veiled;

        /// <summary>The files still to be written again.</summary>
        public readonly ConcurrentDictionary<SegmentKey, HeldFile> Pending = new();

        /// <summary>The files that could not be: held, and hidden behind the veil, for as long as they are there.</summary>
        public readonly ConcurrentDictionary<SegmentKey, HeldFile> Left = new();

        /// <summary>For a preview: <see cref="Environment.TickCount64"/> after which it is let go.</summary>
        public long ExpiresAt;

        /// <summary>For a file a pass could not take: <see cref="Environment.TickCount64"/> of the first pass on end that could not.</summary>
        public readonly ConcurrentDictionary<SegmentKey, long> PutOffSince = new();

        public bool Holds(SegmentInfo seg)
        {
            var key = SegmentKey.Of(seg);
            return (Pending.TryGetValue(key, out var file) || Left.TryGetValue(key, out file)) && file.Is(seg);
        }
    }

    private readonly object _holdLock = new();
    private RowHold[]? _holds;          // null until the unfinished deletions are read; replaced whole, under _holdLock
    private long _lastHoldToken;

    /// <summary>
    /// What <see cref="Holds"/> answers while the deletions a stopped server left could not be read:
    /// no holds, and not for want of any. Told from an empty answer by being this array.
    /// </summary>
    private static readonly RowHold[] HoldsNotRead = new RowHold[0];
    private bool _holdsReadFailed;      // under _holdLock: a read has failed, and was said
    private long _holdsWarnedAt;        // under _holdLock: Environment.TickCount64 of the last time it was said
    internal long _holdsRetryAt;        // under _holdLock: Environment.TickCount64 before which it is not tried again (a test moves it)

    /// <summary>
    /// Whether the deletions a stopped server left unfinished are still unread: the database did not
    /// give them. Which files are held is then not known, so none is merged or written again and no
    /// deletion is previewed, until a read succeeds — it is tried again every <see cref="DeletionsRetry"/>.
    /// </summary>
    public bool DeletionsUnread => ReferenceEquals(Holds(), HoldsNotRead);

    /// <summary>
    /// Held files that have been written again, and what was hidden of each, for a while after: a
    /// reader lists the files of its window and then asks for their veils, and a rewrite that ends
    /// in between has let go of a file the reader still holds open, with every row in it.
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, (HeldFile File, EventVeil Veil, long Until)> _writtenAgain = new();

    /// <summary>How long <see cref="_writtenAgain"/> remembers a file: far longer than a read takes to ask for its veils.</summary>
    internal TimeSpan WrittenAgainMemory = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The holds there are. The first call reads the deletions a stopped server left unfinished and
    /// holds their files again — it comes before the first read of a file and before the first
    /// merge, since each asks here first.
    /// </summary>
    internal RowHold[] Holds() => Volatile.Read(ref _holds) ?? LoadHolds();

    private RowHold[] LoadHolds()
    {
        lock (_holdLock)
        {
            if (_holds is { } loaded) return loaded;
            if (_holdsReadFailed && Environment.TickCount64 < _holdsRetryAt) return HoldsNotRead;

            var holds = new List<RowHold>();
            if (DeletionStore is { } store)
            {
                IReadOnlyList<UnfinishedDeletion> unfinished;
                try { unfinished = store.Unfinished(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Not "there are none": a merge that took a held file would put its events where
                    // nothing hides them, and the deletion would end as done. Nothing is kept of this
                    // answer, and the read is tried again.
                    // Said at once, and again from time to time: a store that merges nothing grows files without end.
                    long failedAt = Environment.TickCount64;
                    if (!_holdsReadFailed || failedAt - _holdsWarnedAt >= (long)DeletionsUnreadWarnEvery.TotalMilliseconds)
                    {
                        _logger.LogWarning(ex,
                            "The deletions of log events could not be read from the database. Until they can be, no log file is " +
                            "merged, no deletion can begin, and the events a deletion had not removed yet are shown");
                        _holdsWarnedAt = failedAt;
                    }
                    _holdsReadFailed = true;
                    _holdsRetryAt    = failedAt + (long)DeletionsRetry.TotalMilliseconds;
                    return HoldsNotRead;
                }
                if (_holdsReadFailed)
                    _logger.LogInformation("The deletions of log events have been read from the database: log files are merged again");
                foreach (var (deletion, pending, left) in unfinished)
                {
                    if (VeilCompiler is not { } compiler)
                    {
                        // Not the deletion's fault, and not for this engine to end: its record stays as it is.
                        _logger.LogError(
                            "Deletion {Id} of log events was not finished, and this engine was given nothing to read its filter " +
                            "with: the events it had not removed yet are shown, and it goes on at the next start that can",
                            deletion.Id);
                        continue;
                    }
                    EventVeil veil;
                    try { veil = compiler.Compile(deletion.Filter, deletion.FromTicks, deletion.ToTicks); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Nothing says which events it hid: none is hidden for it, and none removed.
                        _logger.LogWarning(ex,
                            "Deletion {Id} of log events was not finished, and its filter cannot be read now: it is stopped. " +
                            "The events it had not removed yet are shown again and stay. Filter: {Filter}",
                            deletion.Id, deletion.Filter);
                        try { store.SetState(deletion.Id, LogDeletionState.Stopped, DateTimeOffset.UtcNow); }
                        catch (Exception write) when (write is not OutOfMemoryException)
                        {
                            _logger.LogDebug(write, "Deletion {Id} could not be marked as stopped", deletion.Id);
                        }
                        continue;
                    }
                    var hold = new RowHold(++_lastHoldToken, veil) { Deletion = deletion, Veiled = true };
                    foreach (var file in pending) hold.Pending[file.Key] = file;
                    foreach (var file in left) hold.Left[file.Key] = file;
                    holds.Add(hold);
                    _logger.LogInformation(
                        "Deletion {Id} of log events goes on: {Pending} file(s) to write again, {Left} that could not be",
                        deletion.Id, pending.Count, left.Count);
                }
            }
            var made = holds.ToArray();
            Volatile.Write(ref _holds, made);
            return made;
        }
    }

    /// <summary>Whether a veil holds the file: it is then not to be merged, nor written again for anything else.</summary>
    internal bool IsHeld(SegmentInfo seg)
    {
        var holds = Holds();
        if (ReferenceEquals(holds, HoldsNotRead)) return true;   // any file may be a deletion's: see DeletionsUnread
        foreach (var hold in holds)
        {
            if (!hold.Holds(seg)) continue;
            if (hold.Veiled || Environment.TickCount64 <= Volatile.Read(ref hold.ExpiresAt)) return true;
            // A preview nobody confirmed in its time holds nothing, whether or not a pass has let it
            // go yet. Said under the lock a confirmation is made under: one that read the clock a
            // moment before its time ran out is either done by now, and holds, or has not begun,
            // and will be refused.
            lock (_holdLock)
            {
                if (hold.Veiled) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// What the deletions hide of <paramref name="seg"/>, or null: the veil of each confirmed hold
    /// that has the file, together.
    /// </summary>
    internal EventVeil? DeletionVeilOf(SegmentInfo seg)
    {
        EventVeil? veil = null;
        foreach (var hold in Holds())
            if (hold.Veiled && hold.Holds(seg))
                veil = veil is null ? hold.Veil : new EitherVeil(veil, hold.Veil);
        // Written again a moment ago: the caller listed it before that. With what a deletion that
        // still has its key hides, not in place of it — the two let go of the file at different moments.
        if (!_writtenAgain.IsEmpty && _writtenAgain.TryGetValue(SegmentKey.Of(seg), out var gone) && gone.File.Is(seg))
            veil = veil is null ? gone.Veil : new EitherVeil(veil, gone.Veil);
        return veil;
    }

    /// <summary>
    /// <paramref name="terms"/> with what the deletions hide of each segment added. Nearly always
    /// there is no deletion, and no file one has just written again: the terms' own array is the answer.
    /// </summary>
    private EventVeil?[]? WithDeletionVeils(IReadOnlyList<SegmentInfo> segments, ServiceTermVeil?[]? terms)
    {
        if (Holds().Length == 0 && _writtenAgain.IsEmpty) return terms;

        EventVeil?[]? veils = null;   // not the terms' array: that one takes a veil of terms and nothing else
        for (int i = 0; i < segments.Count; i++)
        {
            if (DeletionVeilOf(segments[i]) is not { } deleted) continue;
            if (veils is null)
            {
                veils = new EventVeil?[segments.Count];
                if (terms is not null) Array.Copy(terms, veils, terms.Length);
            }
            veils[i] = veils[i] is { } term ? new EitherVeil(term, deleted) : deleted;
        }
        return veils ?? terms;
    }

    /// <summary>
    /// Counts a file's rows inside the window less the ones <paramref name="veil"/> hides. A veil of
    /// a deletion is asked of events, so every row is read whole — the slow road, for the files a
    /// deletion holds and for as long as it holds them.
    /// </summary>
    private static void AggregateBehindVeil(SegmentReader reader, LogVolumeAggregator agg, long fromTicks, long toTicks, EventVeil veil)
    {
        if (reader.Info.MaxTimestampTicks < fromTicks || reader.Info.MinTimestampTicks > toTicks) return;

        var hidden = new VeilRowDrop(veil);
        using var rows = new MergingSegmentEventSource([reader]);
        while (rows.TryReadNext(out var ev))
        {
            if (ev.TimestampUtcTicks < fromTicks || ev.TimestampUtcTicks > toTicks) continue;
            if (hidden.Take(in ev)) continue;
            agg.AddByServiceName(ev.TimestampUtcTicks, ev.Level, ev.ServiceName ?? "");
        }
    }

    /// <summary>Hides what either of two veils hides.</summary>
    private sealed class EitherVeil(EventVeil one, EventVeil other) : EventVeil
    {
        public override bool Hides(LogEvent ev) => one.Hides(ev) || other.Hides(ev);
    }

    // ── A preview ────────────────────────────────────────────────────────────

    /// <summary>Whether a deletion is writing files again: one at a time.</summary>
    public bool DeletionRunning
    {
        get
        {
            foreach (var hold in Holds())
                if (hold.Deletion is not null && !hold.Pending.IsEmpty) return true;
            return false;
        }
    }

    /// <summary>
    /// Sees to it that every event the server took before the call is in a file: the tier being
    /// written is flushed, and it and the tiers frozen before it are waited for. False when they are
    /// not all written within <see cref="PreviewDrainWait"/>, or while events wait in a spill file —
    /// a deletion is of files, and a preview counted without them would leave those events behind.
    /// </summary>
    public async Task<bool> DrainToFilesAsync(CancellationToken ct = default)
    {
        if (_write.Spill is not null || SpillFilesPending != 0) return false;

        var live = _write.Hot;
        HotTierSegment[] frozen;
        lock (_frozenLock)
        {
            frozen = new HotTierSegment[_frozenHot.Count];
            for (int i = 0; i < frozen.Length; i++) frozen[i] = _frozenHot[i].Tier;
        }

        long deadline = Environment.TickCount64 + (long)PreviewDrainWait.TotalMilliseconds;
        for (int pause = 10; ; pause = Math.Min(pause * 2, 250))
        {
            // Asked again while it is still the tier being written: a flush that found the store
            // busy has done nothing, and says nothing.
            if (ReferenceEquals(_write.Hot, live) && live.Count != 0) await TryFlushAsync(ct).ConfigureAwait(false);
            if (!HeldInMemory(live, frozen)) return true;
            if (Environment.TickCount64 >= deadline || Volatile.Read(ref _writesClosed) != 0) return false;
            await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether <paramref name="live"/> — the tier that was being written — or a tier of <paramref name="frozen"/> is not a file yet.</summary>
    private bool HeldInMemory(HotTierSegment live, HotTierSegment[] frozen)
    {
        if (ReferenceEquals(_write.Hot, live) && live.Count != 0) return true;
        // Swapped since, or frozen before: listed until its file is.
        lock (_frozenLock)
        {
            for (int i = 0; i < _frozenHot.Count; i++)
            {
                var tier = _frozenHot[i].Tier;
                if (ReferenceEquals(tier, live) || Array.IndexOf(frozen, tier) >= 0) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Holds <paramref name="files"/> for a preview that is about to count what <paramref name="veil"/>
    /// hides of them: no merge takes them until the preview is confirmed, let go or
    /// <see cref="PreviewHoldTime"/> old, so the files a deletion begins with are the files that
    /// were counted. Nothing is hidden yet. There is one preview at a time: the one before is let go.
    /// </summary>
    ///
    /// <para>The files are listed and held between merges — under the merge gate: a merge that had
    /// already chosen one of them would put its rows in a file the preview never counted.</para>
    /// <returns>The preview's token and its files, or null: a merge kept the store for all of <see cref="DeletionMergeWait"/>.</returns>
    /// <exception cref="LogDeletionRefusedException">The record of deletions could not be read (<see cref="DeletionsUnread"/>).</exception>
    public async Task<(long Token, IReadOnlyList<SegmentInfo> Files)?> HoldForPreviewAsync(
        EventVeil veil, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (!await EnterMergeGateAsync(DeletionMergeWait, ct).ConfigureAwait(false)) return null;
        try
        {
            var files = GetSegments(from, to);
            lock (_holdLock)
            {
                // And nothing is written over what could not be read: the holds made here would be all there are.
                if (DeletionsUnread)
                    throw new LogDeletionRefusedException("The server could not read its record of deletions. Try again in a moment.");
                var hold = new RowHold(++_lastHoldToken, veil) { ExpiresAt = Environment.TickCount64 + (long)PreviewHoldTime.TotalMilliseconds };
                foreach (var seg in files) hold.Pending[SegmentKey.Of(seg)] = HeldFile.Of(seg, matches: -1);

                var holds = new List<RowHold>(Holds().Length + 1);
                foreach (var other in Holds())
                    if (other.Deletion is not null) holds.Add(other);   // a preview before this one is let go
                holds.Add(hold);
                Volatile.Write(ref _holds, holds.ToArray());
                return (hold.Token, files);
            }
        }
        finally { Volatile.Write(ref _mergeGate, 0); }
    }

    /// <summary>
    /// The preview has counted: it goes on holding only <paramref name="withMatches"/>, each with
    /// the number of its rows the veil hides. False when the preview is no longer held.
    /// </summary>
    public bool NarrowPreview(long token, IReadOnlyList<HeldFile> withMatches)
    {
        lock (_holdLock)
        {
            // One whose time has run out stays so: a merge may have taken its files by now.
            if (PreviewOf(token) is not { } hold || Environment.TickCount64 > hold.ExpiresAt) return false;
            // Never emptied on the way: a merge asks whether a file is held without this lock, and one
            // that asked between an emptying and a filling would take a file with matches — its
            // events would then be in a file the preview never counted, and stay.
            var kept = new HashSet<SegmentKey>(withMatches.Count);
            foreach (var file in withMatches)
            {
                hold.Pending[file.Key] = file;
                kept.Add(file.Key);
            }
            foreach (var key in hold.Pending.Keys)
                if (!kept.Contains(key)) hold.Pending.TryRemove(key, out _);
            hold.ExpiresAt = Environment.TickCount64 + (long)PreviewHoldTime.TotalMilliseconds;
            hold.Counted   = true;
            return true;
        }
    }

    /// <summary>Lets a preview's files go.</summary>
    public void ReleasePreview(long token)
    {
        lock (_holdLock)
        {
            if (PreviewOf(token) is { } hold) Drop(hold);
        }
    }

    private RowHold? PreviewOf(long token)
    {
        foreach (var hold in Holds())
            if (hold.Token == token && hold.Deletion is null) return hold;
        return null;
    }

    /// <summary>Under <see cref="_holdLock"/>.</summary>
    private void Drop(RowHold gone)
    {
        var holds = new List<RowHold>(Holds().Length);
        foreach (var hold in Holds())
            if (!ReferenceEquals(hold, gone)) holds.Add(hold);
        Volatile.Write(ref _holds, holds.ToArray());
    }

    // ── A deletion ───────────────────────────────────────────────────────────

    /// <summary>
    /// Turns a preview into a deletion: recorded first, then hidden — from here on no reader is
    /// shown what the preview's veil hides of the files it holds — and left to the pass
    /// (<see cref="RunDeletionsOnceAsync"/>) to write those files again.
    /// </summary>
    /// <exception cref="LogDeletionRefusedException">
    /// The preview is no longer held, a file it counted is not the file that is there now, or
    /// another deletion is still writing files again. Nothing is hidden and nothing recorded.
    /// </exception>
    public LogDeletion BeginDeletion(
        long token, string user, string filter, long fromTicks, long toTicks, bool allStored, long events, DateTimeOffset now)
    {
        if (DeletionStore is not { } store) throw new InvalidOperationException("This engine keeps no deletions.");
        lock (_holdLock)
        {
            if (PreviewOf(token) is not { Counted: true } hold || Environment.TickCount64 > hold.ExpiresAt)
                throw new LogDeletionRefusedException("The preview is no longer kept. Preview again.");
            if (DeletionRunning)
                throw new LogDeletionRefusedException("Another deletion is still running. Wait until it is done.");

            var files = new List<HeldFile>(hold.Pending.Count);
            foreach (var file in hold.Pending.Values)
            {
                // A file that went whole since — its term, the disk limit — took events that were
                // counted: what would be removed now is not what was shown.
                if (!_segments.TryGetValue(file.Key, out var seg) || !file.Is(seg))
                    throw new LogDeletionRefusedException("The stored events have changed since the preview. Preview again.");
                files.Add(file);
            }

            var deletion = store.Begin(now, user, filter, fromTicks, toTicks, allStored, events, files);
            // Hidden before it is the pass's: a rewrite asks for the veil of the file it takes.
            hold.Veiled   = true;
            hold.Deletion = deletion;
            if (files.Count == 0) Finish(hold, now);   // nothing matched: done as it begins
            else if (DeletionBegun.CurrentCount == 0) DeletionBegun.Release();
            _logger.LogInformation(
                "Deletion {Id} of log events begun by {User}: {Events} event(s) in {Files} file(s) are hidden and will be removed. Filter: {Filter}",
                deletion.Id, user, events, files.Count, filter);
            return hold.Deletion!;   // as it stands: one that matched nothing is done already
        }
    }

    /// <summary>The deletions, newest first, each as far as it is now.</summary>
    public IReadOnlyList<LogDeletion> Deletions(int limit = 100) => DeletionStore?.List(limit) ?? [];

    /// <summary>
    /// One pass: every file a deletion still holds is written again without what the deletion's
    /// veil hides, oldest first, each under the merge gate and with the store left free in between;
    /// a deletion whose files are all done is finished. Also lets a preview go that is too old, and
    /// a file that could not be written again once it is gone — its term, the limit, or another
    /// deletion that could write it, in this same pass.
    /// </summary>
    public async Task<LogDeletionPassResult> RunDeletionsOnceAsync(CancellationToken ct = default)
    {
        // Not before the server has read which files it has: a held file that is not listed yet
        // has not gone. A scan that failed has ended too, and FilesAreAllListed says what it left.
        await _catalogLoad.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        int  rewritten = 0, left = 0, putOff = 0, finished = 0;
        long events = 0;
        var  now = DateTimeOffset.UtcNow;

        foreach (var (key, gone) in _writtenAgain)
            if (Environment.TickCount64 > gone.Until) _writtenAgain.TryRemove(key, out _);

        foreach (var hold in Holds())
        {
            if (hold.Deletion is null)
            {
                if (Environment.TickCount64 > hold.ExpiresAt)
                    lock (_holdLock) { if (hold.Deletion is null) Drop(hold); }
                continue;
            }

            var pending = new List<HeldFile>(hold.Pending.Values);
            pending.Sort(static (a, b) =>
            {
                int byOldest = a.MaxTicks.CompareTo(b.MaxTicks);
                return byOldest != 0 ? byOldest : a.Key.Id.Value.CompareTo(b.Key.Id.Value);
            });
            bool worked = false;
            for (int i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (worked) await Task.Delay(DeletionPause, ct).ConfigureAwait(false);
                if (!await EnterMergeGateAsync(DeletionMergeWait, ct).ConfigureAwait(false))
                {
                    putOff += pending.Count - i;
                    break;
                }
                // The gate is given back by the rewrite, whatever it ends as.
                HeldRewrite end;
                try { end = await RewriteHeldUnderGateAsync(hold, pending[i], ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    // One file's failure is that file's: the files after it are written again in this pass all the same.
                    _logger.Log(hold.PutOffSince.ContainsKey(pending[i].Key) ? Microsoft.Extensions.Logging.LogLevel.Debug : Microsoft.Extensions.Logging.LogLevel.Warning, ex,
                        "Deletion {Id}: writing file {File} again failed; it is tried again at the next pass",
                        hold.Deletion.Id, pending[i].Key.Id.Value);
                    end = new HeldRewrite(HeldRewriteKind.Later);
                }
                worked = end.Kind != HeldRewriteKind.Gone;
                switch (end.Kind)
                {
                    case HeldRewriteKind.Rewritten:
                        rewritten++;
                        events += end.Events;
                        FileDone(hold, pending[i]);
                        break;
                    case HeldRewriteKind.Gone:
                        FileDone(hold, pending[i]);
                        break;
                    case HeldRewriteKind.Left:
                        left++;
                        FileLeft(hold, pending[i]);
                        break;
                    default:
                        if (GaveUpOn(hold, pending[i])) left++;
                        else putOff++;
                        break;
                }
            }
        }

        // Settled once every deletion has done its writing: a file one could not write again and
        // another has just written is let go by the first in this pass, not the next.
        foreach (var hold in Holds())
        {
            if (hold.Deletion is null) continue;

            // A file that could not be written again and has gone since — its term, the limit, another deletion — hides nothing more.
            foreach (var file in hold.Left.Values)
                if (FilesAreAllListed && (!_segments.TryGetValue(file.Key, out var seg) || !file.Is(seg)))
                {
                    hold.Left.TryRemove(file.Key, out _);
                    Persist(hold, () => DeletionStore!.FileDone(hold.Deletion!.Id, file.Key));
                }

            if (hold.Pending.IsEmpty && hold.Deletion.State != (hold.Left.IsEmpty ? LogDeletionState.Done : LogDeletionState.Incomplete))
            {
                bool ended;
                lock (_holdLock) ended = Finish(hold, now);
                if (ended) finished++;
            }
        }
        return new LogDeletionPassResult(rewritten, events, left, putOff, finished);
    }

    /// <summary>
    /// A held file could not be taken in this pass. True when no pass could take it for
    /// <see cref="DeletionGiveUp"/> on end, and it is now left as it is: hidden, and counted as not
    /// written again — the deletion ends without it, and the next may begin.
    /// </summary>
    private bool GaveUpOn(RowHold hold, HeldFile file)
    {
        long now = Environment.TickCount64;
        if (hold.PutOffSince.TryAdd(file.Key, now))
        {
            _logger.LogInformation(
                "Deletion {Id}: file {File} cannot be written again just now; it is tried again at every pass",
                hold.Deletion!.Id, file.Key.Id.Value);
            return false;
        }
        long waited = now - hold.PutOffSince[file.Key];
        if (waited <= (long)DeletionGiveUp.TotalMilliseconds) return false;

        _logger.LogWarning(
            "Deletion {Id}: file {File} could not be written again for {Hours:0} h and is left as it is. What the deletion " +
            "hides of it stays hidden, and goes when the whole file is past its term",
            hold.Deletion!.Id, file.Key.Id.Value, TimeSpan.FromMilliseconds(waited).TotalHours);
        FileLeft(hold, file);
        return true;
    }

    private void FileDone(RowHold hold, HeldFile file)
    {
        hold.Pending.TryRemove(file.Key, out _);
        hold.PutOffSince.TryRemove(file.Key, out _);
        Persist(hold, () => DeletionStore!.FileDone(hold.Deletion!.Id, file.Key));
    }

    private void FileLeft(RowHold hold, HeldFile file)
    {
        hold.Left[file.Key] = file;
        hold.Pending.TryRemove(file.Key, out _);
        hold.PutOffSince.TryRemove(file.Key, out _);
        Persist(hold, () => DeletionStore!.FileLeft(hold.Deletion!.Id, file.Key));
    }

    /// <summary>
    /// Under <see cref="_holdLock"/>: the deletion has no file left to write again. Done when it holds
    /// none at all — its hold goes — and incomplete while files that could not be written stay hidden.
    /// </summary>
    /// <returns>
    /// False when the record could not be written. The deletion is then as it was for everybody —
    /// its history says running, with every file done — and the next pass ends it.
    /// </returns>
    private bool Finish(RowHold hold, DateTimeOffset now)
    {
        var state = hold.Left.IsEmpty ? LogDeletionState.Done : LogDeletionState.Incomplete;
        var was   = hold.Deletion!;
        var at    = was.FinishedAt ?? now;
        try { DeletionStore!.SetState(was.Id, state, at); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex,
                "Deletion {Id} of log events has no file left to write again, and its record could not be written: it is " +
                "written at the next pass", was.Id);
            return false;
        }
        hold.Deletion = was with { State = state, FinishedAt = at };
        if (state == LogDeletionState.Done) Drop(hold);
        _logger.LogInformation(
            state == LogDeletionState.Done
                ? "Deletion {Id} of log events is done"
                : "Deletion {Id} of log events has written again every file it could; {Left} file(s) could not be, and what it hides of them stays hidden until they go",
            was.Id, hold.Left.Count);
        return true;
    }

    /// <summary>
    /// Writes a step of a deletion to its record. One that cannot be written is said and not
    /// repeated: what is held in memory is what readers and the pass go by, and after a restart a
    /// file the record still lists and the store no longer has reads as done.
    /// </summary>
    private void Persist(RowHold hold, Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Deletion {Id} of log events: a step could not be written to the database", hold.Deletion?.Id);
        }
    }

    /// <summary>
    /// Whether a file that is not listed is a file the store no longer has. Not while it is still
    /// reading its files after a start, nor when that reading left one out that it could not open
    /// (<see cref="QueryAvailability.Degraded"/>): such a file is on the disk with every event in it,
    /// and a deletion that took it for gone would be done — with its events shown again at the
    /// next start that reads the file.
    /// </summary>
    private bool FilesAreAllListed => Availability == QueryAvailability.Available;

    private enum HeldRewriteKind { Later, Rewritten, Gone, Left }

    private readonly record struct HeldRewrite(HeldRewriteKind Kind, long Events = 0);

    /// <summary>
    /// Writes one held file again without what the deletions hide of it. Called holding the merge
    /// gate, which it gives back. The same road as a rewrite for a service's term
    /// (<see cref="RewriteForServiceTermsUnderGateAsync"/>), with one more check: the rows left out
    /// must be as many as the preview counted in the file, by another reading of it — a rewrite
    /// that would leave out another number publishes nothing, and the file stays as it is, hidden.
    /// </summary>
    private async Task<HeldRewrite> RewriteHeldUnderGateAsync(RowHold hold, HeldFile file, CancellationToken ct)
    {
        // Boxed first, as MergeUnderGateAsync is and for its reason.
        try { await Task.Yield(); }
        catch
        {
            Volatile.Write(ref _mergeGate, 0);
            throw;
        }
        try
        {
            _afterDeletionGate?.Invoke();
            long id = hold.Deletion!.Id;

            // Gone whole since — a term, the limit: its events went with it. Where the store is short
            // of files, not listed is not gone: the file is asked for again once they are all listed.
            if (!_segments.TryGetValue(file.Key, out var seg) || !file.Is(seg))
                return new HeldRewrite(FilesAreAllListed ? HeldRewriteKind.Gone : HeldRewriteKind.Later);

            if (MergeAloneBytes(seg) > _mergeSourcesBudgetBytes)
            {
                _logger.LogWarning(
                    "Deletion {Id}: {File} is too large to be written again within the merge memory budget; what the deletion " +
                    "hides of it stays hidden, and goes when the whole file is past its term", id, seg.FilePath);
                return new HeldRewrite(HeldRewriteKind.Left);
            }
            if (!MayBeRewritten(seg)) return new HeldRewrite(HeldRewriteKind.Later);

            SegmentReader reader;
            try { reader = SegmentReader.Open(seg.FilePath); }
            catch (Exception ex)
            {
                if (IsSourceCorruption(ex))
                {
                    _mergeSkip.Add(file.Key);
                    _logger.LogWarning(ex,
                        "Deletion {Id}: {File} is damaged and is left as it is; what the deletion hides of it stays hidden, and " +
                        "goes when the whole file is past its term", id, seg.FilePath);
                    return new HeldRewrite(HeldRewriteKind.Left);
                }
                _logger.LogDebug(ex, "Deletion {Id}: {File} failed to open -- left for the next pass", id, seg.FilePath);
                return new HeldRewrite(HeldRewriteKind.Later);
            }

            // Everything hidden in the file goes at once: a file another deletion could not write
            // again and this one can loses both deletions' rows, and is held by neither once the pass ends.
            int holders = 0;
            foreach (var other in Holds())
                if (other.Veiled && other.Holds(seg)) holders++;
            if (DeletionVeilOf(seg) is not { } veil)
            {
                reader.Dispose();
                return new HeldRewrite(HeldRewriteKind.Later);
            }
            var drop   = new VeilRowDrop(veil) { Expected = holders == 1 ? file.Matches : null };
            // Before the file is let go, for the reader that listed it already.
            _writtenAgain[file.Key] = (file, veil, Environment.TickCount64 + (long)WrittenAgainMemory.TotalMilliseconds);
            var result = new MergeResult();
            await MergeSourcesAsync([seg], [reader], drop, result, ct).ConfigureAwait(false);

            if (result.Output is { } written)
            {
                _logger.LogInformation(
                    "Deletion {Id}: wrote {File} again without {Dropped} event(s); {Left} left ({Before:N0} → {After:N0} bytes)",
                    id, Path.GetFileName(seg.FilePath), drop.Dropped, written.EventCount, seg.CompressedBytes, written.CompressedBytes);
                return new HeldRewrite(HeldRewriteKind.Rewritten, drop.Dropped);
            }
            if (result.Refused is { } why)
            {
                _logger.LogWarning(
                    "Deletion {Id}: {File} is left as it is — {Why}. What the deletion hides of it stays hidden, and goes " +
                    "when the whole file is past its term", id, seg.FilePath, why);
                return new HeldRewrite(HeldRewriteKind.Left);
            }
            if (result.NothingLeft)
            {
                await DeleteSegmentAsync(file.Key, ct).ConfigureAwait(false);
                _logger.LogInformation("Deletion {Id}: removed {File}: all of its {Events} event(s) were to go",
                    id, Path.GetFileName(seg.FilePath), seg.EventCount);
                return new HeldRewrite(HeldRewriteKind.Rewritten, seg.EventCount);
            }
            if (result.NothingDropped) return new HeldRewrite(HeldRewriteKind.Gone);   // nothing of it is hidden: it is as it should be
            if (result.SourcesDamaged)
            {
                _logger.LogWarning(
                    "Deletion {Id}: {File} is damaged and is left as it is; what the deletion hides of it stays hidden, and " +
                    "goes when the whole file is past its term", id, seg.FilePath);
                return new HeldRewrite(HeldRewriteKind.Left);
            }
            return new HeldRewrite(HeldRewriteKind.Later);   // the merge said why
        }
        finally { Volatile.Write(ref _mergeGate, 0); }
    }

}

/// <summary>
/// The rows a veil hides, as what a merge leaves out. A veil is asked of events, and a merge reads
/// rows: each row is shown to the veil as the event a reader would build of it — the same id, time,
/// level, trace, template, service, properties and exception.
///
/// <para>The event is one object, made another row for each, and the properties and the exception
/// are copied into two buffers that are used again for the next: a file is read row by row behind
/// a veil — a rewrite once, a count at every reading — and nothing is made a row. The event does
/// not outlive the question.</para>
/// </summary>
internal sealed class VeilRowDrop(EventVeil veil) : MergeRowDrop
{
    private readonly Row _row = new();
    private byte[] _properties = [];
    private byte[] _exception  = [];

    protected override bool Drops(in SegmentEventRef ev)
    {
        _row.Fill(in ev, Held(ev.Properties, ref _properties), Held(ev.ExceptionPayload, ref _exception));
        return veil.Hides(_row);
    }

    private sealed class Row : LogEvent
    {
        [SetsRequiredMembers]
        public Row()
        {
            Id              = default;
            Timestamp       = default;
            Level           = default;
            MessageTemplate = "";
        }

        public void Fill(in SegmentEventRef ev, ReadOnlyMemory<byte> properties, ReadOnlyMemory<byte> exception) => Refill(
            new Ameto.Core.EventId(ev.Id), new DateTimeOffset(ev.TimestampUtcTicks, TimeSpan.Zero), ev.Level, ev.MessageTemplate,
            ev.TraceIdHi, ev.TraceIdLo, ev.SpanId, ev.ServiceName, properties, exception);
    }

    private static ReadOnlyMemory<byte> Held(ReadOnlySpan<byte> bytes, ref byte[] buffer)
    {
        if (bytes.IsEmpty) return default;
        if (buffer.Length < bytes.Length) buffer = new byte[Math.Max(bytes.Length, buffer.Length * 2)];
        bytes.CopyTo(buffer);
        return buffer.AsMemory(0, bytes.Length);
    }
}
