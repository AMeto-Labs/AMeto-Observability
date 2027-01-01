using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>
/// Executes a <see cref="QueryRequest"/> against the storage engine.
///
/// Execution pipeline for cold-tier segments:
///   0. Pin: every segment of the window snapshot gets a file handle straight away, and every
///      later open maps from it — a merge or retention under the query cannot take a file the
///      query has yet to open (#114; see <see cref="ExecuteAsync"/>).
///   1. Time-range filter on <see cref="SegmentInfo"/> (skip segments outside window).
///   2. Index fast-skip, in the order the merge consumes segments and only as far as the page
///      reaches (a batch at a time, see <see cref="MergeSourcesAsync"/>): the page index of each
///      index group is asked which of the group's pages can hold a row for the filter
///      (<see cref="NarrowPages"/>). A group none of whose pages can is not read, and of the
///      others only the pages left are (<see cref="SegmentPlan"/>). A group that has no index
///      of pages is read whole.
///   3. Page decode via <see cref="SegmentReader"/>, the filter put to each page's columns
///      first where it can be, so that the rows it rules out there are never built.
///   4. Per-event AST evaluation via <see cref="FilterEvaluator"/>.
///
/// Hot-tier events are scanned directly (no index) and merged with the cold stream on
/// the same (Timestamp, EventId) key — one globally ordered stream feeds the limit and
/// the pagination cursor, whatever tier an event happens to live in.
/// Results are emitted in the requested <see cref="QueryDirection"/> order.
/// </summary>
public sealed class QueryExecutor : IColumnScan
{
    private readonly ISegmentProvider       _segments;
    private readonly ILogger<QueryExecutor> _logger;
    private readonly PageIndexChecks        _pageIndexChecks = new();

    /// <param name="options">The server's options, for the budget of the filters' regex cache
    /// (<c>Query.RegexCacheBytes</c>); null leaves the cache at the budget it has.</param>
    public QueryExecutor(
        ISegmentProvider         segments,
        ILogger<QueryExecutor>   logger,
        IOptions<ServerOptions>? options = null)
    {
        _segments = segments;
        _logger   = logger;

        // Once per process: a .NET that no longer says which loop reads a pattern makes searches by a pattern of fixed
        // length ending in $ (ms$) slower, and nothing else would say so.
        Filtering.FilterRegex.WarnIfTheLoopIsUnknown(logger);
        // And the memory its regex cache may hold: Query.RegexCacheBytes, or the share it derives. Once per process
        // too where a .NET does not show how far an automaton has grown, as the cache then cannot see it.
        if (options is not null) Filtering.FilterRegex.CacheBudgetBytes = options.Value.Query.EffectiveRegexCacheBytes;
        Filtering.FilterRegex.WarnIfTheSizeIsUnknown(logger);
    }

    /// <summary>
    /// How much SYNCHRONOUS scanning a query may do before it hands its consumer a pending step
    /// (<see cref="ScanPace"/>). Settable only so a test can make every clock read a yield and see
    /// the yields on a fixture far too small to take the default's 50 ms.
    /// </summary>
    internal TimeSpan ScanYieldInterval { get; init; } = ScanPace.DefaultInterval;

    // ── IQueryExecutor ────────────────────────────────────────────────────────

    public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default)
        => ExecuteAsync(request, sink: null, ct);

    bool IColumnScan.OffersColumns => true;

    IAsyncEnumerable<LogEvent> IColumnScan.ExecuteAsync(QueryRequest request, PageRowSink? sink, CancellationToken ct)
        => ExecuteAsync(request, sink, ct);

    /// <summary>
    /// The same query for a reader that wants something OF the matching events — how many, a sum,
    /// the values of a property — and not the events: where a page of a cold segment can say for
    /// certain which of its rows match (<see cref="CompiledFilter.PageVouch"/>), those rows are
    /// offered to <paramref name="sink"/> off the page's columns, and the ones it takes are never
    /// built and are NOT in the stream.
    ///
    /// <para>Everything else still is, filtered as ever and in order: the hot tier's events, the
    /// rows a page could not vouch for, the rows the sink left, the rows of a file older than v8.
    /// So the matches of the query are the rows the sink took together with the events
    /// enumerated, each exactly once, and a caller adds the two up. The rows the sink takes come
    /// in no order relative to the stream. <see cref="QueryRequest.Count"/> bounds the stream
    /// alone; the sink says for itself when it has enough (<see cref="PageRowSink.Full"/>).</para>
    ///
    /// <para>A request that narrows by more than its filter and window — a level set of its own, a
    /// cursor — is read as if it had no sink: every row comes in the stream.</para>
    /// </summary>
    internal async IAsyncEnumerable<LogEvent> ExecuteAsync(
        QueryRequest request,
        PageRowSink? sink,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // A caller that runs the same request shape over and over (the live tail, once per
        // poll) compiles the filter once and carries it on the request; it is trusted only
        // when it was compiled from this request's own text, so a mismatched pair costs a
        // compile, never a wrong filter. How deep an index was flattened is the index's own to
        // say: each group's section is asked no deeper than it records (PageQuestions).
        var filter = request.Prepared is CompiledFilter prepared
                     && string.Equals(prepared.Expression, request.Filter, StringComparison.Ordinal)
            ? prepared
            : CompiledFilter.Compile(request.Filter);
        int limit  = request.Count;
        int count  = 0;

        // A page of nothing asks for nothing: no snapshot, no pins, no prefilter. The loop below
        // checks its limit AFTER each row now, so without this a count of 0 would get a row; and
        // when the check ran before each row, the same request planned the window and primed a
        // prefilter batch (8 opens over the 40-segment fixture) for a first row it then dropped.
        if (limit <= 0) yield break;

        bool forward  = request.Direction == QueryDirection.Forward;
        var  from     = request.FromUtc;
        var  to       = request.ToUtc;
        var  afterId  = request.AfterEventId;
        var  afterTs  = request.AfterTimestampTicks;
        var  levels   = request.Levels;

        // What a page vouches for is a match of the FILTER, inside the window the reader is given.
        // A level set or a cursor of the request's own is neither, and is applied to built rows.
        PageFilter? vouch = sink is not null && levels is null && afterId is null && afterTs is null ? filter.PageVouch : null;

        // The cursor is the tightest time bound the request carries: everything strictly
        // past it in the query direction was already served, so page k must not re-open
        // and re-decode the segments and blocks page k-1 already walked. Clamp INCLUSIVE
        // at the cursor tick — events sharing the timestamp are tie-broken by id inside
        // the cursor check, and the window checks are themselves inclusive. Guarded to
        // the DateTime range: the cursor comes off the wire, and a garbage value should
        // keep matching nothing (as before) rather than throw from the ctor.
        if (afterTs is long cursorTicks && cursorTicks >= 0 && cursorTicks <= DateTime.MaxValue.Ticks)
        {
            if (forward)
            {
                if (from is null || from.Value.UtcTicks < cursorTicks)
                    from = new DateTimeOffset(cursorTicks, TimeSpan.Zero);
            }
            else
            {
                if (to is null || to.Value.UtcTicks > cursorTicks)
                    to = new DateTimeOffset(cursorTicks, TimeSpan.Zero);
            }
        }

        // @t predicates from the filter's AND-chain are exact bounds too — folded into the
        // window so the catalog filter, zone map and hot header scan prune with them (a
        // `@t >= '...'` filter used to be evaluated per event over the whole catalog). The
        // evaluator re-checks every event regardless, so this can only skip work; the
        // DateTime-range guard mirrors the cursor's.
        if (filter.MinTimestampTicks is long boundMin && boundMin >= 0 && boundMin <= DateTime.MaxValue.Ticks
            && (from is null || from.Value.UtcTicks < boundMin))
            from = new DateTimeOffset(boundMin, TimeSpan.Zero);
        if (filter.MaxTimestampTicks is long boundMax && boundMax >= 0 && boundMax <= DateTime.MaxValue.Ticks
            && (to is null || to.Value.UtcTicks > boundMax))
            to = new DateTimeOffset(boundMax, TimeSpan.Zero);

        // The level set the filter's AND-chain admits is a `levels` parameter the caller
        // did not spell out — the same exactness (it is computed with the evaluator's own
        // comparison), the same pruning: level-split cold segments drop through their
        // header and their pages' filters, hot headers through the mask. The evaluator still re-checks every
        // event, so like the bounds above this can only skip work. A caller's explicit set
        // is kept as given.
        levels ??= filter.DerivedLevels;

        // ── Hot tier ──────────────────────────────────────────────────────────
        // Window/cursor/level filtering and the (@t, id) sort happen at HEADER level
        // inside the reader (HotTierScan) — events are materialised lazily in result
        // order, so a page query allocates ~limit events, not the whole tier.
        //
        // The hot stream is ONE MORE ENTRANT of the k-way merge below, not a prefix
        // of the response. Emitting it wholesale before the cold tier violated the
        // global (ts, id) order whenever the tiers interleave in time (late-arriving
        // events, replicated peer segments), and the violation was not cosmetic: the
        // client's next-page keyset cursor is the last emitted (ts, id), so every
        // not-yet-served cold event on the wrong side of a mis-ordered boundary
        // failed the cursor on all subsequent pages — silently unreachable rows.
        //
        // ── Cold-tier segments (k-way merge) ─────────────────────────────────
        // After Variant B, every segment's blocks are individually sorted by @t,
        // but two segments can overlap in [MinTs..MaxTs] (e.g. a flush that captured
        // some late-arriving events whose @t falls inside a previously flushed
        // segment's window). To preserve a global @t order across segments we run a
        // small k-way merge over per-segment iterators, keyed on (Timestamp, EventId).
        // Segments whose events were already served via the hot reader's frozen
        // tiers are excluded by `covered` to prevent duplicates during the flush
        // window (registered cold segment + still-frozen hot tier overlap).
        long fromTicksGlobal = from?.UtcTicks ?? long.MinValue;
        long toTicksGlobal   = to?.UtcTicks   ?? long.MaxValue;

        // ── The plan: the hot snapshot, the catalog snapshot, and a PIN on every segment ──
        // The merge opens its segments LAZILY, a batch at a time as its front reaches them, and
        // the catalog does not stand still meanwhile: a merge can swap a batch of the window's
        // segments out for its output and unlink them between this snapshot and their open
        // (#114). Opened by path, such a source was simply gone — the prefilter fell back, the
        // scan's own open failed and skipped it without a word — and the output holding its rows
        // was not in this snapshot either. Measured over 40 segments with a merge after the first
        // row: 50 of 252 rows for a filtered query and 25 of 1008 unfiltered, each a stream that
        // ended normally. Until the lazy prefilter (#109) a filtered query mapped every window
        // segment before its first row, which kept the files by accident; an unfiltered one never
        // had even that.
        //
        // So every segment of the window is pinned straight after the snapshot, with a bare
        // handle — an open and a close, ~13 µs a segment measured on Windows, no mapping and no
        // read — and every later open maps FROM the pin rather than resolving the path again. The
        // file then outlives a merge or a retention delete under the query: on Linux the inode
        // survives the unlink; on Windows the unlink fails (see PinShare) and is parked for the
        // retry, which deletes the file once this query lets go — the road a held mapping always
        // took.
        //
        // The pins are THIS method's: released in the finally below, after the merge's own
        // finally has closed every reader mapped from them — the await foreach disposes the merge
        // before control gets there, on every exit: a full page, a consumer stopping early,
        // cancellation, a throw.
        IHotTierReader?   hotReader = null;
        List<SegmentInfo> window    = [];
        SafeFileHandle?[] pins      = [];
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                hotReader = _segments.OpenHotTierReader();
                window    = SnapshotWindow(hotReader.CoveredSegmentKeys, from, to, fromTicksGlobal, toTicksGlobal);
                pins      = window.Count == 0 ? [] : new SafeFileHandle?[window.Count];
                if (BeforePinForTest is { } beforePin) await beforePin(window);

                // A segment that left the catalog before its pin was retired on purpose, by a merge
                // or by retention, and the catalog says which of the two by what it lists NOW: the
                // output, or nothing. So the plan is taken again — the hot snapshot with it, which
                // is what keeps the retake from double-reading a tier flushed in between: a cold
                // re-read alone could list the segments of the tier this hot snapshot still holds
                // as current, which no `covered` set names. Nothing has been read or yielded yet,
                // so a retake costs a catalog read and the pins, and is invisible to the consumer.
                if (!PinWindow(window, pins, from, to, mayRetake: attempt < MaxPlanAttempts)) break;

                ReleasePins(pins);
                hotReader.Dispose();
                hotReader = null;
            }

            // ONE pace for every source below, the hot tier and each segment scan: the scan hands its
            // consumer a pending step at least every ScanYieldInterval of synchronous work, wherever
            // in the merge that work is spent. Without it no step of a real scan is ever pending, and
            // a consumer that sends while the scan works never gets the chance (see ScanPace).
            // What of the window's segments is stored still and not to be shown (EventVeil); asked
            // once, of the plan that stands.
            var veils     = VeilsByFile(window);
            var pace      = new ScanPace(ScanYieldInterval);
            var hotStream = HotEventsAsync(hotReader, filter, from, to, afterTs, afterId, forward, levels, pace, ct);
            // What the segment scans ask each page: the filter's reading of its columns, where it
            // has one, and with it the pace — a page whose rows are all ruled out or handed to a
            // sink yields none, and the scan must still pause between such pages.
            PageRowFilter? pageFilter = (PageRowFilter?)vouch ?? filter.PageFilter;
            var taken = pageFilter is null ? null : new PagesTaken(pageFilter, vouch is null ? null : sink, pace);

            await foreach (var ev in MergeSourcesAsync(hotStream, window, pins, filter, levels, from, to, afterTs, afterId, forward, pace, taken, veils, ct))
            {
                if (ct.IsCancellationRequested) yield break;
                yield return ev;
                // Stop AT the limit, not when the row after it arrives. Checked before each row,
                // the limit made a consumer that reads the stream to its end — the list endpoint,
                // the SSE writer — wait while the merge produced row limit+1, only to drop it, and
                // at a prefilter batch edge that one row costs the whole next batch, doubled: 24
                // segments opened instead of 8 for a page of 44 over the 40-segment fixture (#114).
                if (++count >= limit) yield break;
            }
        }
        finally
        {
            ReleasePins(pins);
            hotReader?.Dispose();
        }
    }

    /// <summary>
    /// The veils of the window's segments by segment, or null when none has one — nearly always,
    /// and then the query pays one call for asking.
    /// </summary>
    private Dictionary<SegmentInfo, EventVeil>? VeilsByFile(List<SegmentInfo> window)
    {
        if (window.Count == 0 || _segments.VeilsOf(window) is not { } veils) return null;

        Dictionary<SegmentInfo, EventVeil>? byFile = null;
        for (int i = 0; i < window.Count && i < veils.Length; i++)
            if (veils[i] is { } veil)
                (byFile ??= new Dictionary<SegmentInfo, EventVeil>(ReferenceEqualityComparer.Instance))[window[i]] = veil;
        return byFile;
    }

    // ── Window snapshot and pins (#114) ───────────────────────────────────────

    /// <summary>
    /// How a pin shares its file: <see cref="FileShare.Read"/>, exactly what a by-path
    /// <see cref="SegmentReader.Open(string, bool)"/> takes (its <c>CreateFromFile</c> opens the
    /// path for read, sharing read), so a pin is no more and no less permissive than the mapping it
    /// stands in for, and the merge planner's and the header scan's own by-path opens go on working
    /// beside it.
    ///
    /// <para>NOT <see cref="FileShare.Delete"/>, deliberately. Without it a Windows unlink of a
    /// pinned file fails with a sharing violation, and the storage engine already has the road for
    /// that: the delete is parked and retried until the query lets go (StorageEngine
    /// ParkSegmentDelete, SettleMergedSources), the merge keeps its manifest for the recovery sweep.
    /// With it the unlink would SUCCEED, and what that leaves depends on the volume — measured on
    /// NTFS here, POSIX semantics take the name at once, even while the file is mapped; under
    /// legacy semantics (FAT, many SMB shares) the file turns delete-pending, keeping its name, failing
    /// every new open and answering <c>File.Exists</c> true — a state the merge's manifest check, the
    /// recovery sweep and the boot scan do not model. Linux ignores the flag either way: the unlink
    /// succeeds and the inode lives as long as the pin.</para>
    ///
    /// <para>NOT <see cref="FileShare.Write"/>: nothing writes a published segment, and a pin
    /// should not be what lets something start.</para>
    /// </summary>
    private const FileShare PinShare = FileShare.Read;

    /// <summary>
    /// How many times a query takes its plan — the hot snapshot, the catalog snapshot, the pins —
    /// for a segment that left the catalog between the snapshot and its pin
    /// (<see cref="PinWindow"/>). One retake answers a merge commit or a retention delete landing in
    /// that window, which is as long as pinning the window takes; a third attempt means it happened
    /// twice in a row, and the last plan goes ahead with what it could pin.
    /// </summary>
    private const int MaxPlanAttempts = 3;

    /// <summary>
    /// Test seam: called with the window's catalog snapshot after it is taken and before any of it
    /// is pinned — the window in which a merge or a retention delete can take a segment out from
    /// under the plan. Called again for every retake. Null in production.
    /// </summary>
    internal Func<IReadOnlyList<SegmentInfo>, ValueTask>? BeforePinForTest { get; set; }

    /// <summary>
    /// Process-wide count of segment files pinned by a query (<see cref="PinWindow"/>), with the
    /// caveats of <see cref="SegmentReader.Opens"/>: a test that reads it needs the assembly's
    /// parallelisation switched off.
    /// </summary>
    internal static long Pins;

    /// <summary>
    /// The other half of <see cref="Pins"/>: pins released, each exactly once
    /// (<see cref="ReleasePins"/> takes the handle out of its slot before closing it). A pin is a
    /// handle with no mapping behind it, so a leaked one is invisible to the reader counters —
    /// and on Windows it is a segment file that can never be deleted while the process lives.
    /// </summary>
    internal static long Unpins;

    /// <summary>
    /// The catalog snapshot of the window: segments overlapping it, minus those the hot snapshot's
    /// frozen tiers still cover. A loop, not the LINQ chain it replaces — two iterators and a
    /// growing list per query, for a list whose size the catalog already gave.
    /// </summary>
    private List<SegmentInfo> SnapshotWindow(
        IReadOnlySet<SegmentKey> covered, DateTimeOffset? from, DateTimeOffset? to, long fromTicks, long toTicks)
    {
        var listed = _segments.GetSegments(from, to);
        var window = new List<SegmentInfo>(listed.Count);
        for (int i = 0; i < listed.Count; i++)
        {
            var s = listed[i];
            if (covered.Contains(SegmentKey.Of(s))) continue;
            if (s.MaxTimestampTicks < fromTicks || s.MinTimestampTicks > toTicks) continue;
            window.Add(s);
        }
        return window;
    }

    /// <summary>
    /// Pins every segment of <paramref name="window"/> into the slot of <paramref name="pins"/> with
    /// the same index. True when the plan has to be taken again: a segment's file was gone and the
    /// catalog no longer lists it.
    ///
    /// <para>A missing file is sorted the way the header aggregation sorts one it meets mid-scan
    /// (StorageEngine.OnHeaderSegmentUnreadable): by whether the catalog STILL SERVES the segment
    /// under its key and at its path.</para>
    /// <list type="bullet">
    /// <item><b>It does not</b>: a merge swapped it out for its output, or retention removed it, and
    /// either way unlinked the file after the entry went. The two mean opposite things for the rows
    /// — in an output this snapshot does not list, or gone — and the header scan has to tell them
    /// apart after the fact, to call a count a floor. Here nothing has been read yet, so the plan is
    /// simply taken again: the next snapshot lists the output, or nothing, and either answer is
    /// whole. Debug, as a race: nothing is damaged.</item>
    /// <item><b>It does</b>: the file went behind the catalog's back, or an import has published its
    /// entry and not landed the file yet (ImportSegment publishes before its move). The segment stays
    /// in the plan unpinned, and its open BY PATH when the merge front reaches it is the retry —
    /// late enough for an import to have landed, and warned by name if it fails too
    /// (<see cref="ReportUnopenable"/>): the header scan's "unreadable", never a silent skip.</item>
    /// </list>
    /// <para>On the last attempt a retired segment stays in the plan unpinned as well, and meets the
    /// same Warning if the query reaches it.</para>
    ///
    /// <para>A file that is there but refuses the open — a sharing violation from another process,
    /// an ACL, the descriptor limit — stays in the plan unpinned too, for the same retry.</para>
    /// </summary>
    private bool PinWindow(
        List<SegmentInfo> window, SafeFileHandle?[] pins, DateTimeOffset? from, DateTimeOffset? to, bool mayRetake)
    {
        List<int>? missing = null;
        for (int i = 0; i < window.Count; i++)
        {
            try
            {
                pins[i] = File.OpenHandle(window[i].FilePath, FileMode.Open, FileAccess.Read, PinShare);
                Interlocked.Increment(ref Pins);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                (missing ??= new List<int>(1)).Add(i);
            }
            catch (Exception ex)
            {
                // Anything else, never the whole query's failure: one segment's open never was.
                // Debug: if the open by path fails as well, ReportUnopenable names the file at
                // Warning, and one refusal logged twice at that level is noise.
                _logger.LogDebug(ex,
                    "Query could not pin segment {File}; it is opened by path if the query reaches it",
                    window[i].FilePath);
            }
        }
        if (missing is null) return false;

        // ONE read of the catalog answers for every missing file, and only a query that met one
        // pays for it.
        var  catalog = _segments.GetSegments(from, to);
        bool retired = false;
        foreach (int i in missing)
        {
            var info = window[i];
            if (Lists(catalog, info))
            {
                _logger.LogDebug(
                    "Segment {File} is in the catalog but its file was not there to pin; it is opened by path if the query reaches it",
                    info.FilePath);
            }
            else
            {
                retired = true;
                _logger.LogDebug(
                    "Segment {File} left the catalog between the query's snapshot and its pin (a merge or retention) — {Action}",
                    info.FilePath, mayRetake
                        ? "taking the plan again"
                        : "out of plan attempts; it is opened by path if the query reaches it");
            }
        }
        return retired && mayRetake;
    }

    /// <summary>
    /// Whether <paramref name="catalog"/> holds <paramref name="info"/>'s segment under its key AND
    /// at its path — the test StorageEngine.CatalogServes makes, for the same reason: a key served
    /// from another path is another file.
    /// </summary>
    private static bool Lists(IReadOnlyList<SegmentInfo> catalog, SegmentInfo info)
    {
        var key = SegmentKey.Of(info);
        for (int i = 0; i < catalog.Count; i++)
        {
            var c = catalog[i];
            if (SegmentKey.Of(c) == key && string.Equals(c.FilePath, info.FilePath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Releases every pin still in <paramref name="pins"/>, emptying each slot first, so a second
    /// call — the retake path, then the finally — closes and counts nothing twice.
    /// </summary>
    private static void ReleasePins(SafeFileHandle?[] pins)
    {
        for (int i = 0; i < pins.Length; i++)
        {
            if (pins[i] is not { } pin) continue;
            pins[i] = null;
            try { pin.Dispose(); } catch { /* best-effort */ }
            Interlocked.Increment(ref Unpins);
        }
    }

    /// <summary>
    /// Opens a window segment for the prefilter or the scan: mapped from its pin when the plan
    /// holds one, by path when it could not take one (see <see cref="PinWindow"/>).
    /// </summary>
    private static SegmentReader OpenSegment(SegmentInfo info, SafeFileHandle? pin) =>
        pin is not null ? SegmentReader.Open(pin, info.FilePath) : SegmentReader.Open(info.FilePath);

    // ── Segments that cannot be opened ────────────────────────────────────────

    /// <summary>Places under the warn-once rule of <see cref="ReportUnopenable"/>; past it, Debug only.</summary>
    private const int WarnedUnopenableCap = 1024;

    /// <summary>
    /// Files <see cref="ReportUnopenable"/> has already named at Warning, by file and by site (the
    /// prefilter's fallback and the scan's skip say different things). Never cleared to make room,
    /// for the reason the header aggregation's set is not: clearing a full set made every file past
    /// the cap warn again on every poll.
    /// </summary>
    private readonly HashSet<(string File, bool Scan)> _warnedUnopenable = new();
    private readonly System.Threading.Lock _warnedUnopenableGate = new();

    /// <summary>
    /// A window segment that could not be opened, named at Warning with its file — ONCE per file and
    /// site, Debug after that.
    ///
    /// <para>It used to be Debug in the prefilter and nothing at all in the scan, which then skipped
    /// the segment: its rows were missing and the stream ended as if whole. Opened by path, a
    /// failure there could be a merge or retention racing the query, and a race is not damage — but
    /// that silence is also exactly how a merge took rows from queries unseen (#114). A PINNED file
    /// cannot have been unlinked under the query, so failing to map it is no race: the bytes are
    /// torn, or the mapping itself failed. And a segment that could not be pinned is one the catalog
    /// still served with no file behind it — the header aggregation's "unreadable", which that path
    /// names at Warning too.</para>
    ///
    /// <para>Once, and not per query, for the header aggregation's reason: the live tail polls, alert
    /// rules tick every 15 s, and a torn file stays in the catalog until the next start quarantines
    /// it — a Warning per query would bury the log.</para>
    /// </summary>
    private void ReportUnopenable(Exception ex, SegmentInfo info, bool pinned, bool scan)
    {
        bool first;
        lock (_warnedUnopenableGate)
            first = _warnedUnopenable.Count < WarnedUnopenableCap && _warnedUnopenable.Add((info.FilePath, scan));

        var level = first ? Microsoft.Extensions.Logging.LogLevel.Warning : Microsoft.Extensions.Logging.LogLevel.Debug;
        if (scan)
            _logger.Log(level, ex,
                "Segment {File} could not be opened (pinned by the query: {Pinned}) — its rows are missing from this query's result",
                info.FilePath, pinned);
        else
            _logger.Log(level, ex,
                "Index prefilter could not open segment {File} (pinned by the query: {Pinned}) — falling back to a full scan of it",
                info.FilePath, pinned);
    }

    /// <summary>
    /// The hot tier as a (ts, id)-sorted async source for the merge. ReadSorted already
    /// applies window, cursor and level filtering at header level, plus whatever of the
    /// filter the header can answer (<see cref="CompiledFilter.HeaderPredicate"/>: level,
    /// trace / span id, service); the compiled filter then runs here, per materialised
    /// event, as the correctness gate — the same division of labour the cold scan uses.
    ///
    /// <para>A materialised hot row carries its exception as a view into the tier's arena,
    /// valid while <paramref name="hotReader"/> is — which is the whole of this enumeration,
    /// and is what lets the filter read <c>@x</c> on every candidate without a copy. A row that
    /// passes leaves the snapshot: the page is serialised after <see cref="ExecuteAsync"/>'s
    /// finally has released the reader, by when the tier may have flushed and freed its blocks,
    /// so the row makes its bytes its own here, once, for the rows kept alone.</para>
    /// </summary>
    private static async IAsyncEnumerable<LogEvent> HotEventsAsync(
        IHotTierReader                hotReader,
        CompiledFilter                filter,
        DateTimeOffset?               from,
        DateTimeOffset?               to,
        long?                         afterTs,
        Ameto.Core.EventId?           afterId,
        bool                          forward,
        HashSet<Ameto.Core.LogLevel>? levels,
        ScanPace                      pace,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var ev in hotReader.ReadSorted(
                     from?.UtcTicks ?? long.MinValue, to?.UtcTicks ?? long.MaxValue,
                     afterTs, afterId?.RawValue, forward, levels, filter.HeaderPredicate))
        {
            if (ct.IsCancellationRequested) yield break;
            if (pace.Due()) await ScanPace.Yield();
            if (!filter.Matches(ev)) continue;
            ev.OwnRawBytes();   // the row outlives the snapshot; its exception was a view into the tier until now
            yield return ev;
        }
    }

    // ── Cold-tier k-way merge ─────────────────────────────────────────────────

    private static readonly Comparer<(long ts, ulong id)> MergeAsc =
        Comparer<(long ts, ulong id)>.Create(static (a, b) =>
            a.ts != b.ts ? a.ts.CompareTo(b.ts) : a.id.CompareTo(b.id));

    private static readonly Comparer<(long ts, ulong id)> MergeDesc =
        Comparer<(long ts, ulong id)>.Create(static (a, b) =>
            a.ts != b.ts ? b.ts.CompareTo(a.ts) : b.id.CompareTo(a.id));

    /// <summary>
    /// Merges the hot-tier stream and events from multiple cold-tier segments preserving
    /// a global (Timestamp, EventId) order. For sorted segments (file format v2+) we
    /// stream blocks lazily; for unsorted legacy segments (v1) we materialise the whole
    /// segment, sort it once, then merge with the rest.
    /// </summary>
    /// <param name="pins">
    /// Index for index with <paramref name="segInfos"/>: the handle pinning each segment's file
    /// since the snapshot, or null where none could be taken (see <see cref="PinWindow"/>). BORROWED
    /// — the caller owns and releases them, after this method's finally has closed every reader
    /// mapped from one.
    /// </param>
    /// <summary>
    /// What a segment scan puts to each page before it builds a row of it: the filter's reading of
    /// the page's columns, the caller's sink where the read has one and the filter vouches for
    /// rows, and the query's one pace (<see cref="ScanPace"/>).
    ///
    /// <para>The pace is here because the rows are not. A scan paused at the rows it looked at
    /// while it built every one of them; a page whose rows are ruled out off its columns, or
    /// handed to a sink, yields none, so a search for something rare would run through the whole
    /// store in one synchronous step and its consumer would never get to send what it has. The
    /// reader asks after every page instead.</para>
    /// </summary>
    /// <param name="until">For a read that hands no rows to the query's sink: it ends when the sink is full all the same.</param>
    private sealed class PagesTaken(PageRowFilter? filter, PageRowSink? sink, ScanPace pace, PageRowSink? until = null) : PageRowSink
    {
        public PageRowFilter? Filter => filter;

        public override void Take(PageColumns page, Span<ulong> rows) => sink?.Take(page, rows);
        public override bool Full          => (sink ?? until) is { Full: true };
        public override bool WantsRowsLeft => sink is { WantsRowsLeft: true };
        public override bool Pause()       => pace.DueNow();
    }

    private async IAsyncEnumerable<LogEvent> MergeSourcesAsync(
        IAsyncEnumerable<LogEvent>           hotStream,
        IReadOnlyList<SegmentInfo>           segInfos,
        SafeFileHandle?[]                    pins,
        CompiledFilter                       filter,
        HashSet<Ameto.Core.LogLevel>?       levels,
        DateTimeOffset?                      from,
        DateTimeOffset?                      to,
        long?                                afterTs,
        Ameto.Core.EventId?                 afterId,
        bool                                 forward,
        ScanPace                             pace,
        PagesTaken?                          taken,
        Dictionary<SegmentInfo, EventVeil>?  veils,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        long fromTicks = from?.UtcTicks ?? long.MinValue;
        long toTicks   = to?.UtcTicks   ?? long.MaxValue;

        // A segment behind a veil is read row by row. What a page vouches for and a sink takes off
        // its columns has not been asked whether it may be shown, so such a segment gets the
        // filter's plain reading of its pages and no sink: every row it does not rule out is built,
        // and comes in the stream if the veil lets it. It is made without a filter too: the read ends
        // when the query's sink is full all the same.
        PagesTaken? rowByRow = veils is null ? null : new PagesTaken(filter.PageFilter, null, pace, until: taken);

        // Priming order, for EVERY segment of the window and before any of them is opened: the
        // merge front moves one way through time, so segments are consumed in that order too —
        // newest MaxTs first going backward, oldest MinTs first going forward. The prefilter
        // walks the same order (see PrimeAsync), which is what lets it stop where the page does.
        // Stable like the OrderBy it replaces (ties keep catalog order): the key carries the
        // input index, so an unstable Array.Sort cannot reorder ties.
        var keyed = new PrimeEntry[segInfos.Count];
        for (int i = 0; i < keyed.Length; i++)
        {
            var s = segInfos[i];
            keyed[i] = new PrimeEntry(forward ? s.MinTimestampTicks : s.MaxTimestampTicks, i, s);
        }
        keyed.AsSpan().Sort(new PrimeOrder(descending: !forward));
        // Each segment travels with its pin from here on — through the prefilter, the priming
        // queue and the scan — so that whichever of them opens it maps the file the snapshot
        // named, not whatever the path holds by then (#114).
        var order = new WindowSegment[keyed.Length];
        for (int i = 0; i < order.Length; i++) order[i] = new WindowSegment(keyed[i].Info, pins[keyed[i].Index]);

        // The priming queue: the segments that survived the prefilter, in priming order, each
        // with the reader the prefilter opened. It is also the only OWNER of those readers — the
        // finally closes every one of them, primed or not. A filter with nothing to ask an index
        // has every segment survive without opening any, so it skips the prefilter outright.
        bool prefilter   = NeedsPrefilter(filter, levels);
        // Once for the query: every prefilter batch asks with them.
        var  levelHints  = LevelHints(levels);
        var  survivors   = new List<PrefilterResult>(prefilter ? Math.Min(order.Length, PrefilterParallelism) : order.Length);
        int  checkedUpTo = 0;                    // order[..checkedUpTo] has been through the prefilter
        int  batch       = PrefilterParallelism; // the next prefilter batch; doubles each time
        if (!prefilter)
        {
            foreach (var s in order) survivors.Add(new PrefilterResult(s.Info, null, null, s.Pin));
            checkedUpTo = order.Length;
        }

        var iterators = new List<IAsyncEnumerator<LogEvent>>();
        try
        {
            // PriorityQueue ordered by (ts, id). For backward (newest-first) we invert
            // the comparer; .NET's PriorityQueue is a min-heap.
            var comparer = forward ? MergeAsc : MergeDesc;
            var heap = new PriorityQueue<IAsyncEnumerator<LogEvent>, (long ts, ulong id)>(comparer);
            int next = 0;

            // The hot tier primes unconditionally: it is RAM-resident (priming costs a
            // header walk, no I/O) and its time bounds are not in the catalog, so it
            // cannot take part in the could-beat check that gates the cold segments.
            var hotIt = hotStream.GetAsyncEnumerator(ct);
            if (await hotIt.MoveNextAsync())
            {
                iterators.Add(hotIt);
                heap.Enqueue(hotIt, (hotIt.Current.Timestamp.UtcTicks, hotIt.Current.Id.RawValue));
            }
            else
            {
                await hotIt.DisposeAsync();
            }

            // A segment can only matter while it could still beat the merge front: going
            // backward its MaxTs is an upper bound on anything it can produce, so once the
            // heap's best is newer than that, neither it nor any later segment (they are
            // ordered) can contribute. Ties prime, so equal timestamps are never dropped. An
            // empty heap has no front yet, and anything could beat it.
            bool CouldBeat(SegmentInfo info) =>
                !heap.TryPeek(out _, out var best)
                || (forward ? info.MinTimestampTicks <= best.ts : info.MaxTimestampTicks >= best.ts);

            // Open segments LAZILY. Priming every surviving segment up front is what made a
            // page cost the whole catalog: an unfiltered `count=50` takes GetSegments(null,
            // null) — every segment there is — memory-maps all of them and decompresses a
            // block from each, only to serve 50 events off the top of the heap. On the
            // sandbox stand that is 291 opens for one page.
            //
            // PREFILTER them lazily too, for the same reason one step earlier. The prefilter
            // used to run over every segment of the window before the first row — open the
            // file, read each group's index sections — and a 50-row page then
            // primed the newest handful of them. A filtered page cost the WINDOW, not the page:
            // on a copy of the sandbox stand, in a 512 MB two-core container with a cold page
            // cache, `['service.name'] = 'Axiom.API'` took 0.10 s over a day and 0.95 s over 90
            // days for the same 50 rows, nearly all of it prefilter. The queue is now filled a
            // batch of the priming order at a time — only when it runs dry, and only while the
            // next unchecked segment could still beat the front: the bound priming already uses,
            // and the order makes that one check answer for every segment after it.
            //
            // Batches double from one wave of the prefilter's parallelism. A page the newest k
            // segments can fill checks fewer than 2k + PrefilterParallelism of them; a filter
            // that has to see the whole window — a rare value, or one that is not there — still
            // gets through it in parallel, in log2(n) rounds instead of one.
            async ValueTask PrimeAsync()
            {
                while (true)
                {
                    // A sink with enough has no use for another segment, and what the stream still
                    // holds its consumer is about to leave.
                    if (taken is { Full: true }) return;

                    if (next == survivors.Count)
                    {
                        if (checkedUpTo == order.Length || !CouldBeat(order[checkedUpTo].Info)) return;

                        int take   = Math.Min(batch, order.Length - checkedUpTo);

                        var passed = await PrefilterSegmentsAsync(
                            new ArraySegment<WindowSegment>(order, checkedUpTo, take),
                            filter, levels, levelHints, fromTicks, toTicks, ct);
                        // Survivors come back in input order and the input is the next slice
                        // of the priming order, so appending keeps the queue ordered.
                        survivors.AddRange(passed);
                        checkedUpTo += take;
                        batch        = Math.Min(batch * 2, order.Length);
                        continue;
                    }

                    if (!CouldBeat(survivors[next].Info)) return;

                    var (segInfo, segPlan, segReader, segPin) = survivors[next++];
                    // The reader is BORROWED — the finally below owns every one of them,
                    // primed or not, so the scan must not dispose what it did not open. So is
                    // the pin, which the scan maps its own reader from when there is none.
                    EventVeil? veil = null;
                    veils?.TryGetValue(segInfo, out veil);
                    var stream = ScanSegmentAsync(segInfo, filter, levels, segPlan, segReader, segPin,
                                                  from, to, afterTs, afterId, !forward, pace,
                                                  veil is null ? taken : rowByRow, veil, ct);
                    var newIt = stream.GetAsyncEnumerator(ct);
                    if (await newIt.MoveNextAsync())
                    {
                        iterators.Add(newIt);
                        heap.Enqueue(newIt, (newIt.Current.Timestamp.UtcTicks, newIt.Current.Id.RawValue));
                    }
                    else
                    {
                        await newIt.DisposeAsync();
                    }
                }
            }

            await PrimeAsync();

            while (heap.Count > 0)
            {
                if (ct.IsCancellationRequested) yield break;

                var it = heap.Dequeue();
                yield return it.Current;

                if (await it.MoveNextAsync())
                    heap.Enqueue(it, (it.Current.Timestamp.UtcTicks, it.Current.Id.RawValue));
                else
                    await it.DisposeAsync();

                // The front just moved; a segment that could not contribute before may be
                // able to now.
                await PrimeAsync();
            }
        }
        finally
        {
            // Anything still in the heap was already disposed when drained, but if the
            // consumer broke out early we must release the remaining mmap handles.
            foreach (var it in iterators)
            {
                try { await it.DisposeAsync(); } catch { /* best-effort */ }
            }

            // …and every reader the prefilter carried, INCLUDING survivors that never primed —
            // the rest of the last batch, for a small page. This is the only owner: the scan
            // borrows, the iterator above closes only what it opened itself, and a batch that
            // failed closed its own before throwing. The PINS are not released here but by
            // ExecuteAsync, which took them, once this has run: a pin outlives every reader
            // mapped from it. Until both have gone those files cannot be deleted on Windows; the
            // merge already handles a source held open by an in-flight query (the delete parked
            // and retried, the manifest kept for the recovery sweep), and the hold is bounded by
            // this query either way.
            foreach (var p in survivors)
            {
                if (p.Reader is { } r)
                {
                    try { r.Dispose(); } catch { /* best-effort */ }
                }
            }
        }
    }

    // ── Index fast-skip: which pages of which groups are read (parallel) ─────

    /// <summary>
    /// Result of the per-segment prefilter: the segment to scan, what the index decided about
    /// each of its groups (<paramref name="Plan"/>; null = read every row of the segment), and
    /// the reader the prefilter already opened.
    ///
    /// <para>OWNERSHIP: <paramref name="Reader"/> belongs to <see cref="MergeSourcesAsync"/>,
    /// which disposes every one of them in its finally — including the segments that never
    /// prime. The scan borrows it and must not dispose it. Null means the prefilter opened
    /// nothing (the no-hint passthrough, or a segment that failed to open) and the scan opens
    /// and closes its own.</para>
    ///
    /// <para>LIFETIME, and the reason this is not a cache: a mapped file cannot be deleted on
    /// Windows, and retention and the merge delete segments while queries run. Bounded by the
    /// QUERY, a held reader is the same hazard the merge already documents and handles — the
    /// catalog entry goes, <c>File.Delete</c> fails, the manifest survives and the recovery
    /// sweep finishes the job once the reader closes. What changes is which segments are held:
    /// the survivors rather than only the primed ones. Anything longer-lived than a query would
    /// need refcounting against the catalog, which is deliberately not attempted here.</para>
    ///
    /// <para><paramref name="Pin"/> is the segment's pin, carried for the scan to map its own
    /// reader from when <paramref name="Reader"/> is null; borrowed like everything else here
    /// (see <see cref="WindowSegment"/>).</para>
    /// </summary>
    private readonly record struct PrefilterResult(
        SegmentInfo Info, SegmentPlan? Plan, SegmentReader? Reader, SafeFileHandle? Pin);

    /// <summary>
    /// What the index decided about each group of ONE surviving segment: the plan the scan reads
    /// the segment by (<see cref="SegmentReader.ReadGroupsAsync"/>), one group at a time, in the
    /// order it walks them.
    ///
    /// <para>A group is in one of three states, each an answer the prefilter gave while it had
    /// the group's index open: nothing of it is read (no page of it can hold a match, it lies
    /// outside the window, or it is empty — the state a slot starts in), all of it is read, or
    /// the pages its index could not rule out are.</para>
    ///
    /// <para><b>Why per group.</b> Each group has an index of its own and keeps the answer that
    /// index gave. One that contributes every row says so without naming any of them, and one
    /// the index says nothing about is read whole without sending the groups beside it to a
    /// full scan.</para>
    ///
    /// <para>Filled by one prefilter worker, then read by the scan's thread, never both at once:
    /// the prefilter batch has completed before any of its survivors is primed. Each slot is
    /// read once and emptied, so a group already read does not keep its page bits for the rest
    /// of the query.</para>
    /// </summary>
    private sealed class SegmentPlan(SegmentReader reader) : ISegmentGroupPlan
    {
        private enum Part : byte { None, Whole, Paged }

        private struct Slot
        {
            public Part     Part;
            public ulong[]? Pages;        // Paged: one bit a block of the group
        }

        private readonly Slot[] _groups = new Slot[reader.Groups.Length];

        /// <summary>Every row of group <paramref name="group"/> is read: the index said so, or said nothing.</summary>
        public void ReadWhole(int group) => _groups[group].Part = Part.Whole;

        /// <summary>Only the pages the group's index could not rule out (<see cref="NarrowPages"/>).</summary>
        public void ReadPages(int group, ulong[] pages) =>
            _groups[group] = new Slot { Part = Part.Paged, Pages = pages };

        GroupRead ISegmentGroupPlan.Read(int group)
        {
            var slot = _groups[group];
            _groups[group] = default;

            return slot.Part switch
            {
                Part.Whole => GroupRead.Whole,
                Part.Paged => GroupRead.OnlyPages(slot.Pages),
                _          => GroupRead.Skip,
            };
        }
    }

    /// <summary>
    /// A window segment and the handle pinning its file since the catalog snapshot (#114), or null
    /// where none could be taken. The pin belongs to <see cref="ExecuteAsync"/>, which releases it
    /// after every reader mapped from it is closed; everything downstream only borrows it.
    /// </summary>
    private readonly record struct WindowSegment(SegmentInfo Info, SafeFileHandle? Pin);

    /// <summary>A window segment keyed for the priming order (see <see cref="PrimeOrder"/>).</summary>
    private readonly record struct PrimeEntry(long Key, int Index, SegmentInfo Info);

    /// <summary>
    /// The priming order — MinTs ascending going forward, MaxTs descending going backward
    /// — with the input index as the tiebreak, so the sort is stable like the LINQ OrderBy
    /// it replaced without the keyed comparer, the iterator chain and the list per query.
    /// </summary>
    private readonly struct PrimeOrder(bool descending) : IComparer<PrimeEntry>
    {
        public int Compare(PrimeEntry a, PrimeEntry b)
        {
            int c = descending ? b.Key.CompareTo(a.Key) : a.Key.CompareTo(b.Key);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        }
    }

    /// <summary>
    /// How many segments the prefilter works on at once: one per core, at most 8 — each one in
    /// flight holds a segment mapped (see <see cref="PrefilterSegmentsAsync"/>). It is
    /// also the merge's FIRST prefilter batch, one wave of this parallelism, so a page the newest
    /// few segments can fill pays for no more of them than that.
    /// </summary>
    internal static readonly int PrefilterParallelism = Math.Min(ProcessLimits.ProcessorCount, 8);

    /// <summary>
    /// Whether <see cref="PrefilterSegmentsAsync"/> has anything to ask an index: a demand of
    /// the filter's (<see cref="CompiledFilter.IndexDemand"/> — an equality, a run of text, an
    /// <c>or</c> of them), or a level set. Without one every segment passes through unopened,
    /// and the merge does that without calling it.
    /// </summary>
    private static bool NeedsPrefilter(CompiledFilter filter, HashSet<Ameto.Core.LogLevel>? levels) =>
        filter.IndexDemand is not null || levels is { Count: > 0 };

    /// <summary>
    /// Asks the page index of every index group of one batch of cold segments, in parallel,
    /// opening each segment's mmap exactly once. Survivors come back in
    /// <paramref name="segInfos"/> order — results are written into a slot per input index, so
    /// the parallel completion order does not leak out — and the merge RELIES on that: it hands
    /// over consecutive slices of its priming order and appends what survives to its priming
    /// queue as is (<see cref="MergeSourcesAsync"/>).
    ///
    /// <para>The unit of prefiltering is the INDEX GROUP, not the file: each group has an index
    /// of its own pages, and one that is ruled out costs a look at that index where it lies in
    /// the mapped file and nothing of the pages.</para>
    /// </summary>
    /// <param name="levelHints">
    /// The level set as index hints (<see cref="LevelHints"/>), or null when the query has none.
    /// </param>
    private async Task<List<PrefilterResult>> PrefilterSegmentsAsync(
        IReadOnlyList<WindowSegment>  segInfos,
        CompiledFilter                filter,
        HashSet<Ameto.Core.LogLevel>? levels,
        (string, object?)[][]?        levelHints,
        long                          fromTicks,
        long                          toTicks,
        CancellationToken             ct)
    {
        // Fast path: nothing to prefilter — pass every segment through. The merge never asks
        // (it primes such a filter straight from the catalog); this keeps the method whole.
        if (!NeedsPrefilter(filter, levels))
        {
            var passthrough = new List<PrefilterResult>(segInfos.Count);
            foreach (var seg in segInfos)
                passthrough.Add(new PrefilterResult(seg.Info, null, null, seg.Pin));
            return passthrough;
        }

        // What this filter asks of a group's page index, worked out at the first group.
        var asked = new PageQuestions(filter, levelHints);

        var results = new PrefilterResult?[segInfos.Count];

        // Bound parallelism conservatively: each prefilter in flight holds a segment mapped
        // and touches its groups' index sections. ProcessorCount, capped at 8, is a good
        // balance between throughput and RAM.
        int degree = Math.Max(1, Math.Min(PrefilterParallelism, segInfos.Count));

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, segInfos.Count),
                new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
                (i, innerCt) =>
                {
                    var seg  = segInfos[i];
                    var info = seg.Info;
                    // NOT a `using`: a surviving segment hands its reader to the scan through
                    // PrefilterResult (see the record's ownership note) and the merge disposes it.
                    // Every other exit from this body disposes it here — `keep` is the one flag
                    // that decides which, and it is set exactly where the result is stored.
                    SegmentReader? reader = null;
                    bool keep = false;
                    try
                    {
                        // From the pin: the file the snapshot named, whatever a merge or retention
                        // has done to the path since (#114).
                        reader = OpenSegment(info, seg.Pin);

                        // A plan is walked group by group, which reads every row only where
                        // the groups ARE the file (SegmentReader.GroupsCoverBlocks). Every file
                        // this build writes is such a file. Of one that is not, the directory
                        // says nothing about the blocks it leaves out — so nothing is asked of
                        // its index and no group of it is ruled out: every row of it is read.
                        if (!reader.GroupsCoverBlocks)
                        {
                            results[i] = new PrefilterResult(info, null, reader, seg.Pin);
                            keep = true;
                            return ValueTask.CompletedTask;
                        }

                        // What the index says about each group of this segment, kept PER GROUP:
                        // the plan the scan reads the segment by (see SegmentPlan). Made at the
                        // first group that survives — so a null plan below is a segment with no
                        // survivor — and dropped again if all it turns out to say is "read
                        // everything".
                        SegmentPlan? plan = null;
                        // True once some group is NOT simply read whole: dropped, or read by the
                        // pages its index left. Until then the segment's answer is "every row".
                        bool narrowed = false;

                        var groups = reader.Groups;
                        for (int g = 0; g < groups.Length; g++)
                        {
                            ref readonly var grp = ref groups[g];
                            if (grp.EventCount == 0) continue;
                            // Group time bounds are exact, so this drops a group's index sections
                            // without reading them. The reader's per-event window check remains
                            // the correctness gate. NOT counted as narrowing: the reader prunes by
                            // the same window itself, so a plan made only to leave such a group
                            // out would buy nothing. In a plan that exists for another reason the
                            // group's slot stays empty and it is not read.
                            if (grp.MaxTs < fromTicks || grp.MinTs > toTicks) continue;

                            // A group's index names no rows: it says which of the group's pages
                            // cannot hold one, and the rest are read with the filter put to their
                            // columns. A group WITHOUT one — its first index section does not begin
                            // as a page index does: a flush that ran before the builder was wired,
                            // or a section of a kind this build does not read — has had nothing
                            // proved about its rows, so all of them are read. That is all it
                            // means: the groups beside it keep the answers of their own.
                            ulong[]? pages = null;
                            var verdict = reader.IndexSectionLead(g) == PageIndexSection.Magic
                                ? NarrowPages(reader, g, asked, out pages, _pageIndexChecks)
                                : GroupVerdict.NoInformation;
                            switch (verdict)
                            {
                                case GroupVerdict.Dropped:
                                    narrowed = true;
                                    break;
                                case GroupVerdict.Named:
                                    plan ??= new SegmentPlan(reader);
                                    plan.ReadPages(g, pages!);
                                    narrowed = true;
                                    break;
                                default:
                                    plan ??= new SegmentPlan(reader);
                                    plan.ReadWhole(g);
                                    break;
                            }
                        }

                        // Every group rejected ⇒ the segment holds nothing this query can match.
                        if (plan is null) return ValueTask.CompletedTask;

                        // EVERY group that could contribute contributes EVERY one of its rows:
                        // the plan would say "whole" for each. Saying so with no plan is the
                        // same scan over the same rows — the plain block walk — and it is the
                        // level-only filter's normal shape against a level-split store.
                        var scanPlan = narrowed ? plan : null;
                        results[i] = new PrefilterResult(info, scanPlan, reader, seg.Pin);
                        keep = true;
                    }
                    catch (Exception ex)
                    {
                        // On error, don't skip the segment — fall back to a full scan
                        // so we never silently lose data due to a transient I/O hiccup. The
                        // reader is NOT carried over: whatever went wrong may be the mapping
                        // itself, and the scan's own Open is the retry.
                        //
                        // An OPEN that failed is not that hiccup any more: a pinned file cannot
                        // have been unlinked under the query, and an unpinned one is a file the
                        // catalog served without one behind it (see PinWindow). Named at Warning,
                        // once per file. A failure past the open — reading the index — keeps its
                        // Debug: the full scan reads the blocks without it, and loses nothing.
                        if (reader is null)
                            ReportUnopenable(ex, info, pinned: seg.Pin is not null, scan: false);
                        else
                            _logger.LogDebug(ex, "Index prefilter failed for segment {Id}, falling back to full scan", info.Id);
                        results[i] = new PrefilterResult(info, null, null, seg.Pin);
                    }
                    finally { if (!keep) reader?.Dispose(); }
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
        }
        catch
        {
            // Cancellation, or a fault Parallel.ForEachAsync surfaces after some bodies have
            // already stored their reader. Nothing downstream will ever see those results, so
            // this is the only place that can close them.
            DisposeReaders(results);
            throw;
        }

        var surviving = new List<PrefilterResult>(segInfos.Count);
        for (int i = 0; i < results.Length; i++)
            if (results[i] is { } r)
                surviving.Add(r);
        return surviving;
    }

    /// <summary>Closes every reader a prefilter result still owns. Best-effort and idempotent
    /// per slot — a double dispose on <see cref="SegmentReader"/> is harmless, an unclosed
    /// mapping is a file that cannot be deleted.</summary>
    private static void DisposeReaders(PrefilterResult?[] results)
    {
        for (int i = 0; i < results.Length; i++)
        {
            if (results[i] is { Reader: { } r })
            {
                try { r.Dispose(); } catch { /* best-effort */ }
                results[i] = null;
            }
        }
    }

    // ── A group indexed by pages ───────────────────────────────────────────────

    /// <summary>Pages a page index ruled out, and pages it left to be read, over the process: what a test counts.</summary>
    internal static long PagesRuledOut, PagesLeftToRead;

    /// <summary>
    /// What a page index says about one group: <see cref="GroupVerdict.Dropped"/> when no page can
    /// hold a row for the filter, <see cref="GroupVerdict.Named"/> with the pages that may
    /// (<paramref name="pages"/>, one bit a block), <see cref="GroupVerdict.EveryRow"/> when all of
    /// them may, and <see cref="GroupVerdict.NoInformation"/> when the index cannot be asked: a
    /// section this build cannot use (<see cref="PageIndexSection.TryOpen"/>), or a filter it has
    /// nothing to ask about. The last two read the group whole.
    ///
    /// <para>The section is asked WHERE IT LIES in the mapped file
    /// (<see cref="SegmentReader.ReadIndexSection"/>): megabytes a group, of which a question
    /// touches a few bits a page. Its checksum is over all of it, so it is computed only for a
    /// section that has a question to answer, and — with <paramref name="checks"/> — only when
    /// these bytes were not found sound a little while ago (<see cref="PageIndexChecks"/>).
    /// Without it, as a test asks, every call computes it.</para>
    /// </summary>
    internal static GroupVerdict NarrowPages(
        SegmentReader reader, int group, PageQuestions asked, out ulong[]? pages, PageIndexChecks? checks = null)
    {
        var narrowing = new PageNarrowing(reader, group, asked, checks);
        var verdict   = reader.ReadIndexSection(group, ref narrowing,
            static (ReadOnlySpan<byte> section, ref PageNarrowing n) => n.Ask(section));
        pages = narrowing.Pages;
        return verdict;
    }

    /// <summary>One group's question to its page index, and the pages it left.</summary>
    private struct PageNarrowing(SegmentReader reader, int group, PageQuestions asked, PageIndexChecks? checks)
    {
        public ulong[]? Pages;

        public GroupVerdict Ask(ReadOnlySpan<byte> section)
        {
            int blocks = reader.Groups[group].BlockCount;
            if (!PageIndexSection.TryOpen(section, blocks, out var index, checksum: false)) return GroupVerdict.NoInformation;

            var question = asked.For(index.Shape);
            if (question.AsksNothing) return GroupVerdict.NoInformation;

            if (checks is null)
            {
                if (!index.ChecksumHolds()) return GroupVerdict.NoInformation;
            }
            else
            {
                var bytes = IndexGroupFingerprint.Of(reader, group);
                if (!checks.IsSound(reader.Info.FilePath, group, in bytes))
                {
                    if (!index.ChecksumHolds()) return GroupVerdict.NoInformation;
                    checks.FoundSound(reader.Info.FilePath, group, in bytes);
                }
            }

            var bits = new ulong[(blocks + 63) >> 6];
            int left = index.Narrow(question, bits);
            Interlocked.Add(ref PagesRuledOut, blocks - left);
            Interlocked.Add(ref PagesLeftToRead, left);

            if (left == 0)      return GroupVerdict.Dropped;
            if (left == blocks) return GroupVerdict.EveryRow;
            Pages = bits;
            return GroupVerdict.Named;
        }
    }

    /// <summary>
    /// One filter's question to the page indexes of a query (<see cref="PageIndexQuestion"/>). A
    /// question depends on how a section was built — its fold table, the shape of its grams, the
    /// depth its properties were flattened to — and every section a build writes is built alike,
    /// so the last one made is kept and nearly always the one asked for. Shared by the prefilter's
    /// parallel bodies: what is kept is immutable, and two bodies that both make it make the same
    /// thing.
    ///
    /// <para>A section is asked through the demand of the filter AS ITS OWN DEPTH ALLOWS
    /// (<see cref="CompiledFilter.ForIndexDepth"/>): a section written when the server flattened
    /// less holds nothing of a deeper value, and its filters of text are keyless — the absence of
    /// what the builder never walked down to would read as proof that no row holds it.</para>
    ///
    /// <para>An equality on a path one of whose keys reads as a position in a list never comes
    /// here: the filter has no demand for it (<see cref="CompiledFilter.MayReachAListByAKey"/>,
    /// where a hint's key is decided). <c>Items['0']</c> and <c>Items.0</c> reach a list's first
    /// element as <c>Items[0]</c> does, and the walk files a list's elements under the list's own
    /// name — so the bucket such a path spells, <c>Items.0</c>, is the one a MAP with that key is
    /// filed in, and a page of lists would be ruled out by it.</para>
    ///
    /// <para>With each equality on a client's property go the keys of an event's own map its value
    /// can be read through (<see cref="TopLevelKeys"/>): a group that knows no bucket of the
    /// equality is asked whether any of its rows has such a key, and one where none has holds no
    /// row for the equality (<see cref="PageIndexSection.Has"/>).</para>
    ///
    /// <para>The question follows the demand's tree: what the filter requires TOGETHER a page must
    /// meet together, and of an <c>or</c> one branch or another
    /// (<see cref="PageIndexQuestion.Maker"/>). An equality that is not asked leaves an
    /// <c>and</c> to its other parts, and an <c>or</c> with nothing to ask.</para>
    /// </summary>
    internal sealed class PageQuestions(CompiledFilter filter, (string, object?)[][]? levelHints)
    {
        private PageIndexQuestion? _last;

        public PageIndexQuestion For(PageIndexShape shape)
        {
            var last = Volatile.Read(ref _last);
            if (last is not null && last.Shape == shape) return last;

            var maker = new PageIndexQuestion.Maker(shape);
            var asked = Put(filter.ForIndexDepth(shape.Depth).IndexDemand, maker);

            // A level set is one demand more: a page must hold a row of one of its levels.
            PageIndexQuestion.Demand? levels = null;
            if (levelHints is { Length: > 0 })
            {
                var oneOf = new (string property, object? value)[levelHints.Length];
                for (int i = 0; i < oneOf.Length; i++) oneOf[i] = levelHints[i][0];
                levels = maker.Equal(oneOf);
            }

            var made = maker.Ask(maker.All([asked, levels]));
            Volatile.Write(ref _last, made);
            return made;
        }

        /// <summary>
        /// A demand of the filter's as a section of the maker's shape can be asked it; null where
        /// it cannot be asked at all — whatever the maker cannot believe (a spelling this host
        /// compares otherwise than the section's table folds it).
        /// </summary>
        private static PageIndexQuestion.Demand? Put(IndexDemand? demand, PageIndexQuestion.Maker maker)
        {
            switch (demand)
            {
                case IndexDemand.Equal equal:
                    // The demand with no bucket is the message template's (IndexDemand.Equal.Key).
                    if (equal.Key.Length == 0) return maker.Template(equal.Values);
                    return maker.Equal(equal.Key, equal.Values, TopLevelKeys(equal.Key));

                case IndexDemand.Range range:
                    return maker.Range(range.Key, range.Literal,
                                       above: range.Op is CompareOp.Gt or CompareOp.Ge,
                                       inclusive: range.Op is CompareOp.Ge or CompareOp.Le,
                                       TopLevelKeys(range.Key));

                case IndexDemand.Text text:
                    return maker.Text([text.Run]);

                case IndexDemand.All all:
                    return maker.All(Put(all.Parts, maker));

                case IndexDemand.Any any:
                    return maker.Any(Put(any.Parts, maker));

                default:
                    return null;
            }
        }

        private static PageIndexQuestion.Demand?[] Put(IndexDemand[] parts, PageIndexQuestion.Maker maker)
        {
            var put = new PageIndexQuestion.Demand?[parts.Length];
            for (int i = 0; i < parts.Length; i++) put[i] = Put(parts[i], maker);
            return put;
        }

        /// <summary>
        /// The keys of an event's own map through which the evaluator reads the property a hint is
        /// for (<c>FilterEvaluator.GetValue</c>): the path's first key, under which the rest of it
        /// is walked, and the whole path spelled with its dots, which is how ONE key of that name
        /// is read. Null for a field of the header, which is read off no map.
        ///
        /// <para>A hint's key is the path without its subscripts (<c>CompiledFilter</c>'s
        /// flattened key). A subscript is never the first key the evaluator walks from, and a path
        /// with one has no reading as a single key — so what is named here is everything the path
        /// with its subscripts is read through, and one key more at the most. A key too many costs
        /// a group that has it a read; a key too few would cost the rows that are read through
        /// it.</para>
        /// </summary>
        internal static string[]? TopLevelKeys(string hintKey)
        {
            if (hintKey.Length == 0 || BuiltinFields.IsIndexBucket(hintKey)) return null;

            int sep = hintKey.IndexOf(PropertyPath.Separator);
            return sep < 0 ? [hintKey] : [hintKey[..sep], hintKey.Replace(PropertyPath.Separator, '.')];
        }

    }

    /// <summary>
    /// The level set as index hints, one single-predicate list per level, or null when the query
    /// names no level.
    ///
    /// <para>The levels PARAMETER prunes through the same index the <c>@l = '...'</c> FILTER
    /// uses. It used to prune nothing: an errors-only dashboard query decoded every block of
    /// every surviving segment only for the per-event level check to reject nearly all of it.
    /// A page is kept when it may hold a row of ANY level of the set
    /// (<see cref="PageIndexQuestion"/>).</para>
    /// </summary>
    private static (string, object?)[][]? LevelHints(HashSet<Ameto.Core.LogLevel>? levels)
    {
        if (levels is not { Count: > 0 }) return null;

        var hints = new (string, object?)[levels.Count][];
        int i = 0;
        foreach (var level in levels)
            hints[i++] = [(ClefFields.Level, level.ToSeqString())];
        return hints;
    }

    /// <summary>What one index group's page index says about a filter: the answer <see cref="NarrowPages"/> gives.</summary>
    internal enum GroupVerdict : byte
    {
        /// <summary>No page of the group can hold a row for the filter. It is not read.</summary>
        Dropped,

        /// <summary>Every page of the group may hold one: the group is read whole.</summary>
        EveryRow,

        /// <summary>Only the pages named may hold one; the others are not read.</summary>
        Named,

        /// <summary>
        /// The index has nothing to say about the group's rows — the group has none this build can
        /// use, or the filter asks nothing of it. Read like <see cref="EveryRow"/>, and a different
        /// statement: that one is an answer the index gave, this one is the absence of any.
        /// </summary>
        NoInformation,
    }

    // ── Segment scan ──────────────────────────────────────────────────────────

    /// <param name="borrowed">
    /// The reader the prefilter already opened for this segment, or null. When non-null this
    /// method does NOT dispose it — <see cref="MergeSourcesAsync"/> owns every prefilter reader
    /// and closes them all in one place, because a segment that never primes has no iterator to
    /// close it. Opening the file twice per segment per query was the cost being removed: a
    /// file open, a CreateFromFile, a CreateViewAccessor over the whole file and a
    /// block-index parse, 40 of them for a 20-segment query.
    /// </param>
    /// <param name="pin">
    /// The handle pinning the segment's file since the snapshot, or null; what this method maps its
    /// own reader from when <paramref name="borrowed"/> is null. Borrowed as well: the query
    /// releases it, after this iterator's reader has gone.
    /// </param>
    /// <param name="plan">
    /// What the prefilter decided about each index group of the segment
    /// (<see cref="SegmentPlan"/>); null to read every row. A plan is made over
    /// <paramref name="borrowed"/> and is never there without it.
    /// </param>
    private async IAsyncEnumerable<LogEvent> ScanSegmentAsync(
        SegmentInfo info,
        CompiledFilter filter,
        HashSet<Ameto.Core.LogLevel>? levels,
        SegmentPlan? plan,
        SegmentReader? borrowed,
        SafeFileHandle? pin,
        DateTimeOffset? from,
        DateTimeOffset? to,
        long? afterTs,
        Ameto.Core.EventId? afterId,
        bool reversed,
        ScanPace pace,
        PagesTaken? taken,
        EventVeil? veil,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        SegmentReader? opened = null;
        if (borrowed is null)
        {
            try
            {
                opened = OpenSegment(info, pin);
            }
            catch (Exception ex)
            {
                // The segment's rows are lost to this query. This used to happen without a word —
                // a bare `catch { yield break; }` — which is how a merge under the query could take
                // 202 of 252 rows from a filtered search and leave nothing in the log (#114). The
                // pin closes that race; whatever still fails here is named (ReportUnopenable).
                ReportUnopenable(ex, info, pinned: pin is not null, scan: true);
                yield break;
            }
        }

        var reader = borrowed ?? opened!;
        try
        {
            // Every segment is v2+: events inside each block are sorted by @t and
            // blocks themselves are sorted, so we can stream lazily without buffering.
            //
            // With a plan the file is walked a group at a time, and each group is read as the
            // plan says when the walk reaches it. The plan belongs to the reader the prefilter
            // opened; a scan that opened its own has none, and reads everything.
            //
            // Either way the filter reads each page's columns first, where it can
            // (CompiledFilter.PageFilter), and the rows it rules out there are never built.
            //
            // A read with a sink asks the same of the filter's fuller reading, which rules out no
            // less and vouches besides; the rows the sink takes are not among those that follow.
            // And the reader pauses by the query's pace after each page it puts to the filter.
            var events = plan is not null && borrowed is not null
                ? reader.ReadGroupsAsync(plan, taken?.Filter, taken, from, to, reversed, ct)
                : reader.ReadEventsAsync(taken?.Filter, taken, from, to, reversed, ct);
            // An event the veil hides is not one the filter could leave undecided (CompiledFilter.PartialReason).
            bool veilFirst = veil is not null && filter.MayRunOutOfTime;
            await foreach (var ev in events)
            {
                // The reader asks this itself where there is a filter to put to the pages.
                if (taken is { Filter: null, Full: true }) yield break;
                if (pace.Due()) await ScanPace.Yield();
                if (!InWindow(ev, from, to)) continue;
                if (!AfterCursor(ev, afterTs, afterId, !reversed)) continue;
                if (levels != null && !levels.Contains(ev.Level)) continue;
                if (veilFirst && veil!.Hides(ev)) continue;
                if (!filter.Matches(ev)) continue;
                if (!veilFirst && veil is not null && veil.Hides(ev)) continue;
                yield return ev;
            }
        }
        finally { opened?.Dispose(); }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static bool InWindow(LogEvent ev, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from.HasValue && ev.Timestamp < from.Value) return false;
        if (to.HasValue   && ev.Timestamp > to.Value)   return false;
        return true;
    }

    /// <summary>(timestamp, eventId) pagination cursor — see <see cref="QueryCursor.After"/>.</summary>
    private static bool AfterCursor(LogEvent ev, long? afterTs, Ameto.Core.EventId? afterId, bool forward)
        => QueryCursor.After(ev.Timestamp.UtcTicks, ev.Id.RawValue, afterTs, afterId?.RawValue, forward);
}
