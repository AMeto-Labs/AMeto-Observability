using System.Collections.Concurrent;
using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Storage;

/// <summary>What a listed service has in the log store: its events in segment files, and the oldest of them.</summary>
/// <param name="Events">Events in segment files; what is still in memory or in the write-ahead log is not counted.</param>
/// <param name="OldestTicks">UTC ticks of the start of the quarter-hour the oldest event lies in; 0 with no event.</param>
public readonly record struct ServiceStored(long Events, long OldestTicks);

/// <summary>What one pass over the terms of services did.</summary>
/// <param name="RewrittenFiles">Files written again without the events past their term, or removed because nothing in them was left to keep.</param>
/// <param name="RemovedEvents">Events those files lost.</param>
/// <param name="FreedBytes">Bytes given back: the files before less the files after.</param>
/// <param name="PutOff">Files due for a rewrite that this pass left for the next: a merge held the files, or one could not be read or written just now.</param>
public sealed record ServiceTermsRunResult(int RewrittenFiles, long RemovedEvents, long FreedBytes, int PutOff, DateTimeOffset RanAt)
{
    public static ServiceTermsRunResult Nothing(DateTimeOffset at) => new(0, 0, 0, 0, at);
}

/// <summary>
/// Retention terms of services (Settings → Retention, "Terms by service"): a service's events of a
/// level kept for the service's own number of days.
///
/// <para>A segment file holds one level and every service's events of it, and that stays so: the
/// flush is not split by service. So a term of a service's own is kept in two steps.
/// <b>Whole files</b> (<see cref="EnforceRetentionAsync(DateTimeOffset, CancellationToken)"/>): a
/// file goes when everything in it is past its term — the service's own where it has one, the
/// level's otherwise. <b>Rows</b> (<see cref="EnforceServiceTermsAsync(CancellationToken)"/>): a
/// file that holds events past their term beside events that are not is written again without the
/// first — a merge of one file, through the merge's own commit, so a stop at any point leaves
/// either the file as it was or the new one in its place. <see cref="ServiceTermRuling"/> is the
/// rule both go by.</para>
///
/// <para>What a file holds by service is its counts summary's to say — one small read a file,
/// once, since a file never changes. A file with no summary is read by its headers; one that
/// cannot say at all is kept for the longest term anything of its level has, never less.</para>
/// </summary>
public sealed partial class StorageEngine
{
    /// <summary>
    /// The terms of services. Null in an engine nothing gave a store — a test's, a tool's — and
    /// then every file goes by its level's term, as before there were any.
    /// </summary>
    public ServiceTermsStore? ServiceTermsStore { get; set; }

    /// <summary>How long past its own term an event may lie before its file is written again for it.</summary>
    internal static readonly TimeSpan ServiceTermGrace = TimeSpan.FromDays(1);

    /// <summary>How long a rewrite waits for a merge in progress before it leaves its file to the next pass.</summary>
    internal TimeSpan ServiceTermMergeWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long the merge gate is left free after a file a pass wrote again, before it takes the
    /// next: longer than the step a pass that waits for the gate looks at it by
    /// (<see cref="EnterMergeGateAsync"/>), so that the disk limit's pass is not kept out by a
    /// queue of rewrites.
    /// </summary>
    internal TimeSpan ServiceTermPause = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long one pass goes on taking files to write again. What it has not reached by then is
    /// the next pass's: a long queue — the first pass after a term was shortened — must not keep
    /// merges, which look at the gate only now and then, or the retention run behind it, waiting
    /// for its end.
    /// </summary>
    internal TimeSpan ServiceTermPassBudget = TimeSpan.FromMinutes(20);

    /// <summary>
    /// What each file holds of the listed services, kept with the catalog entry it was read for — a
    /// key can come to name another file (a merged replica's, pushed again by a reinstalled peer),
    /// an entry cannot — and with the terms it was read for: saved again, they may list others.
    /// A null <c>Runs</c>: the file has no summary and its headers give none either — for good.
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, (SegmentInfo For, ServiceTerms Terms, SegmentServiceRuns? Runs)> _serviceRuns = new();

    /// <summary>Files a rewrite was refused for since the process started, each said once.</summary>
    private readonly ConcurrentDictionary<SegmentKey, byte> _serviceTermUnfitSaid = new();

    /// <summary>
    /// Files a rewrite found damaged since the process started: each said once, and not opened for
    /// a rewrite again. Its own, not the merge's skip-list: that one also holds whole files — the
    /// others of a batch one damaged file was in, an anchor nothing merged with — and those are
    /// written again like any other.
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, byte> _serviceTermDamaged = new();

    /// <summary>Called once a pass holds the merge gate for a file, before it reads the terms again (tests).</summary>
    internal Action? _afterServiceTermGate;

    /// <summary>Called with each file a pass is about to rewrite (tests).</summary>
    internal Action<SegmentInfo>? _beforeServiceTermRewrite;

    /// <summary>
    /// Test seam: what a file is taken to hold, in place of what its summary says — a summary that
    /// is wrong is not something a test can write a file with. <c>Said</c> false: read as ever.
    /// </summary>
    internal Func<SegmentInfo, (bool Said, SegmentServiceRuns? Runs)>? _serviceRunsSeam;

    /// <summary>The terms a pass at <paramref name="now"/> goes by, or null when no service has a term of its own.</summary>
    private ServiceTermRuling? ServiceTermRulingAt(DateTimeOffset now, out bool unreadable)
    {
        var terms = ServiceTermsStore?.Get() ?? ServiceTerms.None;
        unreadable = terms.IsUnreadable;
        return terms.HasOwnTerms && !unreadable
            ? new ServiceTermRuling(terms, _retentionStore.GetPolicy(), now, ServiceTermGrace)
            : null;
    }

    // ── What a reader is not shown ───────────────────────────────────────────

    /// <summary>The clock a reader's veils are made by. A test's own, to stand a year from the files it wrote.</summary>
    internal Func<DateTimeOffset> _veilNow = static () => DateTimeOffset.UtcNow;

    /// <summary>The horizons of the terms in force, for the quarter-hour the clock is in.</summary>
    private volatile ServiceTermHorizons? _termHorizons;

    private ServiceTermHorizons HorizonsAt(ServiceTerms terms, DateTimeOffset now)
    {
        long slot = SegmentCountsSummary.SlotOf(now.UtcTicks);
        var kept = _termHorizons;
        if (kept is null || kept.NowSlot != slot || !ReferenceEquals(kept.Terms, terms))
            _termHorizons = kept = new ServiceTermHorizons(terms, slot);   // two readers may each make one: the same one
        return kept;
    }

    /// <inheritdoc/>
    public EventVeil?[]? VeilsOf(IReadOnlyList<SegmentInfo> segments) =>
        WithDeletionVeils(segments, ServiceTermVeilsOf(segments, _veilNow()));

    /// <summary>
    /// The rows of each of <paramref name="segments"/> that are past their term and still in its
    /// file — between a term running out and the pass that writes the file again, which is an hour
    /// for what goes with the level and up to a day and an hour for a service's own term. A reader
    /// that showed them would show events for a day that the terms say are gone, and then stop.
    ///
    /// <para>Null for a segment with nothing to hide, and null altogether when no segment has:
    /// with no terms of services, with terms that could not be read (nothing is removed for a
    /// term then, so nothing is hidden for one), and for every file young enough. Costs a
    /// comparison a segment; a file old enough to hold something past a term is asked what the
    /// last pass read of it, and is veiled unless that says no listed service is in it. No file
    /// is opened here.</para>
    /// </summary>
    internal ServiceTermVeil?[]? ServiceTermVeilsOf(IReadOnlyList<SegmentInfo> segments, DateTimeOffset now)
    {
        // A table that could not be read lists nothing (ServiceTerms.Unreadable): it has no own terms.
        if (segments.Count == 0 || ServiceTermsStore?.Get() is not { HasOwnTerms: true } terms) return null;

        var horizons = HorizonsAt(terms, now);
        var policy   = _retentionStore.GetPolicy();
        ServiceTermVeil?[]? veils = null;
        ServiceTermVeil? rows = null, withLevel = null;   // the two there are, one object each
        for (int i = 0; i < segments.Count; i++)
        {
            var  seg     = segments[i];
            bool byLevel = seg.IsExpired(policy, now);
            if (!byLevel && SegmentCountsSummary.SlotOf(seg.MinTimestampTicks) >= horizons.Latest) continue;
            if (_serviceRuns.TryGetValue(SegmentKey.Of(seg), out var kept) && ReferenceEquals(kept.For, seg)
                && ReferenceEquals(kept.Terms, terms) && kept.Runs is { } runs && !horizons.HidesAnyOf(runs, byLevel))
                continue;

            veils ??= new ServiceTermVeil?[segments.Count];
            veils[i] = byLevel ? withLevel ??= new ServiceTermVeil(horizons, true) : rows ??= new ServiceTermVeil(horizons, false);
        }
        return veils;
    }

    /// <summary>
    /// What <paramref name="seg"/> holds of the services <paramref name="terms"/> list. False when
    /// that could not be found out just now (the file is held, or gone): asked again by the next
    /// pass. True with a null <paramref name="runs"/> when the file cannot say at all.
    /// </summary>
    internal bool TryServiceRunsOf(SegmentInfo seg, ServiceTerms terms, out SegmentServiceRuns? runs)
    {
        var key = SegmentKey.Of(seg);
        if (_serviceRuns.TryGetValue(key, out var kept) && ReferenceEquals(kept.For, seg) && ReferenceEquals(kept.Terms, terms))
        {
            runs = kept.Runs;
            return true;
        }

        runs = null;
        try
        {
            if (_serviceRunsSeam?.Invoke(seg) is { Said: true } said)
            {
                runs = said.Runs;
                _serviceRuns[key] = (seg, terms, runs);
                return true;
            }

            SegmentCountsSummary? summary = null;
            try { summary = SegmentCountsSummary.Read(seg.FilePath, seg); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || FileBounds.DescribesContent(ex))
            {
                // Not readable this way: the headers below say whether it is readable at all.
            }
            if (summary is null)
            {
                using var reader = SegmentReader.Open(seg.FilePath);
                var counts = new SegmentCountsBuilder();
                reader.SummariseHeaders(counts);
                summary = counts.Build(seg.EventCount, seg.MinTimestampTicks, seg.MaxTimestampTicks);
            }
            if (summary is not null) runs = SegmentServiceRuns.From(summary, terms);   // null: the builder gave up, or its counts are not the header's
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held, or gone since the listing: the catalog's business. Not kept: asked again.
            _logger.LogDebug(ex, "Service terms: {File} could not be read for what it holds", seg.FilePath);
            return false;
        }
        catch (Exception ex) when (FileBounds.DescribesContent(ex))
        {
            // Damaged: it cannot say, now or later.
            _logger.LogDebug(ex, "Service terms: {File} is damaged and cannot say what it holds", seg.FilePath);
            runs = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing a file is read by should fail another way. One that does is that file's
            // alone: every other file's term is kept, and this one is kept for the longest.
            _logger.LogWarning(ex,
                "Service terms: {File} could not be read for what it holds; it is kept until the longest term of its level",
                seg.FilePath);
            runs = null;
        }

        _serviceRuns[key] = (seg, terms, runs);
        return true;
    }

    /// <summary>Forgets what was read of files the catalog no longer names, and for terms no longer in force.</summary>
    private void PruneServiceRuns()
    {
        var terms = ServiceTermsStore?.Get();
        foreach (var kept in _serviceRuns)
            if (!ReferenceEquals(kept.Value.Terms, terms)
                || !_segments.TryGetValue(kept.Key, out var named) || !ReferenceEquals(named, kept.Value.For))
                _serviceRuns.TryRemove(kept);
        foreach (var said in _serviceTermUnfitSaid)
            if (!_segments.ContainsKey(said.Key))
                _serviceTermUnfitSaid.TryRemove(said);
        foreach (var damaged in _serviceTermDamaged)
            if (!_segments.ContainsKey(damaged.Key))
                _serviceTermDamaged.TryRemove(damaged);
    }

    /// <summary>
    /// Whether a retention pass removes <paramref name="seg"/> whole, with services' own terms in
    /// force: everything in it is past its term. A file past the longest term anything of its level
    /// has goes unread, whatever it holds. Short of that, one that cannot say what it holds stays
    /// until that longest term, and one that cannot be read just now stays for the next pass —
    /// unless it is gone: an entry whose file is not there has nothing a longer term could keep,
    /// and goes by its level as it always has.
    /// </summary>
    private bool ExpiredByServiceTerms(SegmentInfo seg, ServiceTermRuling ruling)
    {
        if (ruling.ExpiredWhoeverItHolds(seg)) return true;
        if (!TryServiceRunsOf(seg, ruling.Terms, out var runs))
            return ruling.ExpiredByLevel(seg) && Look(seg.FilePath) == Presence.Gone;
        return runs is not null && ruling.Judge(seg, runs) == TermVerdict.Remove;
    }

    public Task<ServiceTermsRunResult> EnforceServiceTermsAsync(CancellationToken ct = default) =>
        EnforceServiceTermsAsync(DateTimeOffset.UtcNow, ct);

    /// <summary>
    /// One pass over the rows: every file that holds events past their service's term by a grace
    /// or more, beside events that stay, is written again without everything past its term. Files
    /// are taken oldest first, one at a time under the merge gate.
    ///
    /// <para>A pass does not keep the gate, nor go on for as long as it has files. After a file it
    /// leaves the gate free for <see cref="ServiceTermPause"/> — a pass that waits for the gate,
    /// the disk limit's, gets it there — and it takes no new file once it has run for
    /// <see cref="ServiceTermPassBudget"/>: the rest are counted as put off and are the next
    /// pass's. So a long queue — the first pass after a term was shortened — holds merges and the
    /// retention run behind it back for that long and no longer.</para>
    /// </summary>
    /// <param name="now">The moment the terms are counted back from: the clock's, but for a test.</param>
    internal async Task<ServiceTermsRunResult> EnforceServiceTermsAsync(DateTimeOffset now, CancellationToken ct)
    {
        PruneServiceRuns();
        if (ServiceTermRulingAt(now, out _) is not { } ruling) return ServiceTermsRunResult.Nothing(now);

        var due = new List<SegmentInfo>();
        foreach (var seg in _segments.Values)
            if (TryServiceRunsOf(seg, ruling.Terms, out var runs) && runs is not null && ruling.Judge(seg, runs) == TermVerdict.Rewrite)
                due.Add(seg);
        if (due.Count == 0) return ServiceTermsRunResult.Nothing(now);
        due.Sort(static (a, b) =>
        {
            int byNewest = a.MaxTimestampTicks.CompareTo(b.MaxTimestampTicks);
            return byNewest != 0 ? byNewest : string.CompareOrdinal(a.FilePath, b.FilePath);
        });

        int  rewritten = 0, putOff = 0;
        long events = 0, freed = 0;
        long started = Environment.TickCount64;
        bool worked  = false;   // the file before this one had the gate for more than a look
        for (int i = 0; i < due.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0 && Environment.TickCount64 - started >= (long)ServiceTermPassBudget.TotalMilliseconds)
            {
                // The pass has had its time: what is left is the next pass's.
                putOff += due.Count - i;
                break;
            }
            // Whoever waits for the gate gets it before the next file does.
            if (worked) await Task.Delay(ServiceTermPause, ct).ConfigureAwait(false);
            if (!await EnterMergeGateAsync(ServiceTermMergeWait, ct).ConfigureAwait(false))
            {
                // A merge holds the files and goes on holding them: the rest waits for the next pass too.
                putOff += due.Count - i;
                break;
            }
            // The gate is given back by the rewrite, whatever it ends as.
            var end = await RewriteForServiceTermsUnderGateAsync(due[i], now, ct).ConfigureAwait(false);
            worked = end.PutOff || end.Events > 0;
            if (end.PutOff) putOff++;
            else if (end.Events > 0)
            {
                rewritten++;
                events += end.Events;
                freed  += end.FreedBytes;
            }
        }
        return new ServiceTermsRunResult(rewritten, events, freed, putOff, now);
    }

    /// <summary>What <see cref="RewriteForServiceTermsUnderGateAsync"/> did with one file.</summary>
    private readonly record struct ServiceTermRewrite(long Events, long FreedBytes, bool PutOff)
    {
        /// <summary>Nothing to do: the file is gone, or by the terms as they now are it is no longer due.</summary>
        public static ServiceTermRewrite NotDue => default;
        public static ServiceTermRewrite Later  => new(0, 0, true);
    }

    /// <summary>
    /// Writes <paramref name="seg"/> again without the events past their term. The caller has taken
    /// the merge gate, and this gives it back.
    ///
    /// <para><b>By the terms as they are once the pass holds the files</b>, not as they were when it
    /// listed them: a term made longer while the pass waited for a merge keeps what the old one
    /// would have dropped, and a row cannot be brought back.</para>
    ///
    /// <para>Built with the owner builder for the reason <see cref="MergeUnderGateAsync"/> is: it
    /// holds the gate across the merge's waits.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<ServiceTermRewrite> RewriteForServiceTermsUnderGateAsync(SegmentInfo seg, DateTimeOffset now, CancellationToken ct)
    {
        // Boxed first, as MergeUnderGateAsync is and for its reason: a box that could not be
        // allocated at the first real suspension — the await of the merge — would skip the finally
        // that lets go of the gate, while the merge ran on. A failure at the yield runs this catch.
        try { await Task.Yield(); }
        catch
        {
            Volatile.Write(ref _mergeGate, 0);
            throw;
        }
        try
        {
            _afterServiceTermGate?.Invoke();
            var key = SegmentKey.Of(seg);

            // Still the file that was listed, not one a merge has taken since.
            if (!_segments.TryGetValue(key, out var current) || !ReferenceEquals(current, seg)) return ServiceTermRewrite.NotDue;
            if (ServiceTermRulingAt(now, out _) is not { } ruling) return ServiceTermRewrite.NotDue;
            if (!TryServiceRunsOf(seg, ruling.Terms, out var runs)) return ServiceTermRewrite.Later;
            if (runs is null || ruling.Judge(seg, runs) != TermVerdict.Rewrite) return ServiceTermRewrite.NotDue;
            if (_serviceTermDamaged.ContainsKey(key)) return ServiceTermRewrite.NotDue;   // said when it was found, and no pass will do it
            if (MergeAloneBytes(seg) > _mergeSourcesBudgetBytes)
            {
                // Not a thing the next pass changes: the budget is the process's. Its events past
                // their term go with the file, when all of it is past its term.
                if (_serviceTermUnfitSaid.TryAdd(key, 0))
                    _logger.LogWarning(
                        "Service terms: {File} is too large to be written again within the merge memory budget; its events past " +
                        "their term stay until the whole file is past its term", seg.FilePath);
                return ServiceTermRewrite.NotDue;
            }
            if (!MayBeRewritten(seg)) return ServiceTermRewrite.Later;
            // A deletion by a filter holds it, or its preview: that writes it again first, and the
            // file it leaves is this pass's to judge like any other.
            if (IsHeld(seg)) return ServiceTermRewrite.Later;
            _beforeServiceTermRewrite?.Invoke(seg);

            SegmentReader reader;
            try { reader = SegmentReader.Open(seg.FilePath); }
            catch (Exception ex)
            {
                // As the merge planner has it: damage is the file's and will not heal; anything
                // else is the moment's.
                if (IsSourceCorruption(ex))
                {
                    _mergeSkip.Add(key);   // no merge has to open it to find out
                    LeftDamaged(key, seg, ex);
                    return ServiceTermRewrite.NotDue;
                }
                _logger.LogDebug(ex, "Service terms: {File} failed to open -- left for the next pass", seg.FilePath);
                return ServiceTermRewrite.Later;
            }

            var drop   = ruling.DropFor(seg);
            var result = new MergeResult();
            await MergeSourcesAsync([seg], [reader], drop, result, ct).ConfigureAwait(false);

            if (result.Output is { } written)
            {
                _logger.LogInformation(
                    "Service terms: wrote {File} again without {Dropped} event(s) past their term; {Left} left ({Before:N0} → {After:N0} bytes)",
                    Path.GetFileName(seg.FilePath), drop.Dropped, written.EventCount, seg.CompressedBytes, written.CompressedBytes);
                return new ServiceTermRewrite(drop.Dropped, seg.CompressedBytes - written.CompressedBytes, false);
            }
            if (result.NothingLeft)
            {
                // What the summary counted as staying is not there to stay: the file goes as one
                // with everything past its term does.
                await DeleteSegmentAsync(key, ct).ConfigureAwait(false);
                _logger.LogInformation("Service terms: removed {File}: none of its {Events} event(s) was left to keep",
                    Path.GetFileName(seg.FilePath), seg.EventCount);
                return new ServiceTermRewrite(seg.EventCount, seg.CompressedBytes, false);
            }
            if (result.NothingDropped)
            {
                // Its summary names events past their term that its rows do not hold. Written again
                // it would be the same file, every pass: it is taken as one that cannot say.
                _serviceRuns[key] = (seg, ruling.Terms, null);
                _logger.LogWarning(
                    "Service terms: {File} holds no event past its term though its counts say so; it is kept until the longest term of its level",
                    seg.FilePath);
                return ServiceTermRewrite.NotDue;
            }
            if (result.SourcesDamaged)
            {
                // The merge said how it failed, and will not take the file again. What that is to
                // the terms is said here.
                LeftDamaged(key, seg, null);
                return ServiceTermRewrite.NotDue;
            }
            return ServiceTermRewrite.Later;   // the merge said why
        }
        finally { Volatile.Write(ref _mergeGate, 0); }
    }

    /// <summary>A file a rewrite found damaged: said once, and no pass of this process opens it for a rewrite again.</summary>
    private void LeftDamaged(SegmentKey key, SegmentInfo seg, Exception? ex)
    {
        _serviceTermDamaged.TryAdd(key, 0);
        _logger.LogWarning(ex,
            "Service terms: {File} is damaged and is left as it is; its events past their term stay until the whole " +
            "file is past its term", seg.FilePath);
    }

    /// <summary>
    /// Whether a rewrite may take <paramref name="seg"/> as its source now: the merge planner's own
    /// rules for a source (<see cref="SelectMergeBatch"/>), less the ones that are about merging
    /// small files together, and the two that do not pass — damage and the memory budget — which
    /// the caller has asked. Under the merge gate.
    /// </summary>
    private bool MayBeRewritten(SegmentInfo seg)
    {
        if (IndexSinkFactory is null && !_allowIndexlessMerge) return false;         // never a file without its indexes
        if (_outputsWithKeptManifest.ContainsKey(seg.FilePath)) return false;        // its own merge is not settled yet
        if (HasOldFormatTwin(SegmentKey.Of(seg))) return false;                      // the old file of its events is not put away yet
        if (!_undecidedMergeOutputs.IsEmpty && OverlapsUndecidedMergeOutput(seg)) return false;
        if (seg.LargestPageStagedBytes == 0) return false;                           // its pages are not walked yet
        if (seg.NodeId.Value == _options.NodeId.Value && LevelIdsAFlushOwns() is { } owned && owned.Contains(seg.Id.Value))
            return false;                                                            // a flush still owns that level
        return true;
    }

    /// <summary>
    /// What each service <paramref name="terms"/> list has in segment files. A file that cannot be
    /// read just now, or cannot say what it holds, is left out: the numbers are then a floor.
    ///
    /// <para>The first call for a table reads every file's summary — a small read a file — and
    /// the calls after it only those of files that are new.</para>
    /// </summary>
    public IReadOnlyDictionary<string, ServiceStored> MeasureServices(ServiceTerms terms, CancellationToken ct = default)
    {
        var stored = new Dictionary<string, ServiceStored>(terms.Rows.Count, StringComparer.Ordinal);
        foreach (var row in terms.Rows) stored[row.Service] = default;
        if (stored.Count == 0) return stored;

        foreach (var seg in _segments.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryServiceRunsOf(seg, terms, out var runs) || runs is null) continue;
            foreach (ref readonly var run in runs.Runs.AsSpan())
            {
                if (!stored.TryGetValue(run.Service, out var sum)) continue;
                long first = SegmentCountsSummary.UnixEpochTicks
                           + run.FirstSlot * (long)SegmentCountsSummary.SlotSeconds * SegmentCountsSummary.TicksPerSecond;
                stored[run.Service] = new ServiceStored(
                    sum.Events + run.Count,
                    sum.OldestTicks == 0 || first < sum.OldestTicks ? first : sum.OldestTicks);
            }
        }
        return stored;
    }
}
