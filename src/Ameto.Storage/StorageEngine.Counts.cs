using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── Counts summaries (see SegmentCountsSummary and SegmentCountsStore) ─────────

    /// <summary>
    /// <c>counts.db</c>: every segment's counts at three resolutions, on disk. Null when it cannot be
    /// opened; every segment is then counted from its file's section or by a scan, as before it.
    /// </summary>
    private readonly SegmentCountsStore? _countsStore;

    /// <summary>
    /// Test seam: false turns the summary road off entirely — no summary is read, built or stored
    /// — so a test can hold the header scan's answer against the summary's on the same data.
    /// </summary>
    internal bool _countSummaries = true;

    /// <summary>Test seam: false makes the flush and the merge write segments without a counts section, as before it existed.</summary>
    internal bool _segmentsCarryCounts = true;

    internal SegmentCountsStore? CountsStoreForTest => _countsStore;

    /// <summary>Test seam: called for each segment a backfill pass is about to summarise.</summary>
    internal Action<SegmentInfo>? _beforeBackfillSegment;

    /// <summary>Test seam: backfill passes begun in this process.</summary>
    internal int BackfillPassesForTest => Volatile.Read(ref _backfillPasses);
    private int _backfillPasses;

    /// <summary>Test seam: summaries built by scans of a counting request so far.</summary>
    internal int SummaryBuildsForTest => Volatile.Read(ref _summaryBuilds);
    private int _summaryBuilds;

    /// <summary>What the last backfill pass found: segments in the catalog, and how many have a row in <c>counts.db</c>.</summary>
    public CountsSummaryProgress CountsSummaries => Volatile.Read(ref _countsProgress) ?? CountsSummaryProgress.NotYet;
    private CountsSummaryProgress? _countsProgress;

    /// <summary>
    /// Adds a segment that lies wholly inside the window, and has no row in the store, from its
    /// file's own 15-minute section; with <paramref name="store"/> it builds the summary and stores
    /// the row for next time, without it it adds straight from the section's bytes and builds
    /// nothing. False when the file carries none (written before summaries, or its writer gave up)
    /// or could not be read: the caller then scans it, and the scan's handling of a missing or
    /// damaged file is the one that decides what that means.
    /// </summary>
    private bool TryCountFromFileSection(SegmentInfo info, LogVolumeAggregator local, int bucketSeconds, bool store)
    {
        if (!store)
        {
            try { return SegmentCountsSummary.TryAddFromFile(info.FilePath, info, local, bucketSeconds); }
            catch (Exception) { return false; }
        }

        SegmentCountsSummary? summary;
        try { summary = SegmentCountsSummary.Read(info.FilePath, info); }
        catch (Exception) { return false; }
        if (summary is null) return false;
        summary.AddTo(local, bucketSeconds);
        TryStore(info, summary);
        return true;
    }

    /// <summary>
    /// Scans a segment that lies wholly inside the window and has no summary anywhere — one written
    /// before summaries existed — and stores the summary the scan yields, so no later window, and no
    /// later process, decodes it again. A scan that throws keeps what it added (see the caller) and
    /// stores nothing; one whose count or bounds disagree with the catalog's stores that the segment
    /// has no summary, so it is not built again.
    /// </summary>
    private void AggregateAndSummarise(SegmentReader reader, SegmentInfo info, LogVolumeAggregator local,
                                       long fromTicks, long toTicks)
    {
        Interlocked.Increment(ref _summaryBuilds);
        var counts = new SegmentCountsBuilder();
        reader.AggregateAndSummariseHeaders(local, counts, fromTicks, toTicks);
        TryStore(info, counts);
    }

    /// <summary>
    /// Stores a summary, or a builder's, outside the scan's own failure handling: every event was
    /// added already, so a failure here — only an allocation can fail before the store's own catch —
    /// costs the row, never the segment's place in the answer.
    /// </summary>
    private void TryStore(SegmentInfo info, SegmentCountsBuilder counts)
    {
        try { _countsStore?.TryUpsert(info, counts.Build(info.EventCount, info.MinTimestampTicks, info.MaxTimestampTicks)); }
        catch (Exception) { /* the row is lost; the count is not */ }
    }

    private void TryStore(SegmentInfo info, SegmentCountsSummary summary)
    {
        try { _countsStore?.TryUpsert(info, summary); }
        catch (Exception) { /* the row is lost; the count is not */ }
    }

    /// <summary>
    /// One pass of the counts backfill: every cold segment the catalog serves gets its row in
    /// <c>counts.db</c> — from its file's section if it carries one, else from one header scan —
    /// newest first, since recent windows are the ones looked at; then the rows of segments that
    /// have left the catalog are cleared. A segment with a matching row costs nothing, so a pass
    /// over a store that is up to date is one read of the fingerprints and a comparison.
    ///
    /// <para>It runs at <paramref name="dutyCycle"/> of one thread: after each segment it rests for
    /// the time that segment took, scaled, so a 512 MB two-core host keeps serving while a month of
    /// older segments is summarised. Progress is the store itself: a pass stopped half way (a
    /// shutdown, a deploy) resumes where it stopped.</para>
    ///
    /// <para>Two things stop it short. A store it cannot read or write gives it nothing to do but
    /// decode for nothing, so the pass ends there and the next one tries again. And the sweep, which
    /// deletes the row of every key the catalog does not hold, runs only over a catalog that has
    /// finished loading with nothing left unread: during the boot scan the catalog is a partial
    /// view, and every row it has not reached yet would look stale (review of #158, M1).</para>
    /// </summary>
    internal async Task<CountsBackfillResult> BackfillCountsOnceAsync(CancellationToken ct, double dutyCycle = 0.25)
    {
        Interlocked.Increment(ref _backfillPasses);
        var store = _countsStore;
        if (store is null) return default;

        // Read BEFORE the snapshot: a catalog that has finished loading by now is whole for the
        // snapshot taken after it.
        bool catalogWhole = _catalogLoad.IsCompletedSuccessfully && Volatile.Read(ref _catalogScanShort) == 0;
        var segments = new List<SegmentInfo>(_segments.Values);
        segments.Sort(static (a, b) => b.MaxTimestampTicks.CompareTo(a.MaxTimestampTicks));
        if (!store.TryReadFingerprints(out var rows))
            return new CountsBackfillResult(segments.Count, 0, 0, 0, 0, 0, 0, StoppedOnStoreFailure: true);

        int already = 0, fromFiles = 0, scanned = 0, none = 0, failed = 0;
        foreach (var info in segments)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.TryGetValue(SegmentKey.Of(info), out var fp) && fp.Matches(info)) { already++; continue; }
            _beforeBackfillSegment?.Invoke(info);

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            SegmentCountsSummary? summary = null;
            bool read = false;
            try { summary = SegmentCountsSummary.Read(info.FilePath, info); read = summary is not null; }
            catch (Exception) { /* not readable this way: the scan below says whether it is readable at all */ }

            if (!read)
            {
                try
                {
                    using var reader = SegmentReader.Open(info.FilePath);
                    var counts = new SegmentCountsBuilder();
                    reader.SummariseHeaders(counts);
                    summary = counts.Build(info.EventCount, info.MinTimestampTicks, info.MaxTimestampTicks);
                }
                catch (Exception)
                {
                    // Gone (merged or deleted since the snapshot) or unreadable: the catalog's and the
                    // scan's business, not the backfill's. A later pass looks again.
                    failed++;
                    continue;
                }
            }

            // A store that will not take this row will not take the next: stop decoding for nothing.
            if (!store.TryUpsert(info, summary))
                return new CountsBackfillResult(segments.Count, already, fromFiles, scanned, none, failed + 1, 0, StoppedOnStoreFailure: true);
            if (summary is null) none++;
            else if (read) fromFiles++;
            else scanned++;

            if (dutyCycle is > 0 and < 1)
            {
                double spentMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(spentMs * (1 / dutyCycle - 1)), ct).ConfigureAwait(false);
            }
        }

        int swept = 0;
        if (catalogWhole)
        {
            swept = store.DeleteStale(rows, key => _segments.TryGetValue(key, out var current) ? current : null);
            int summarised = already + fromFiles + scanned + none;
            Volatile.Write(ref _countsProgress, new CountsSummaryProgress(segments.Count, summarised, DateTimeOffset.UtcNow));
        }
        return new CountsBackfillResult(segments.Count, already, fromFiles, scanned, none, failed, swept);
    }
}
