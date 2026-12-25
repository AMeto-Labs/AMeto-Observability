using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The built-in trace tools. Each reads through the trace engine's own interfaces — the TraceQL
/// executor the Traces page runs, the span search, the per-service sidecars — and differs from the
/// page only in what it does with the result: narrows it to the spans the profile sees, hides what
/// the traces rules hide, and writes it in as few characters as carry the meaning.
///
/// <para><b>Only visible spans, everywhere.</b> A profile limited to services is shown and counted
/// by the spans of those services alone: a trace is found by them (the scope is part of the
/// predicate, <see cref="TraceGuard"/>), its row is made of them, and its tree starts, lasts and
/// counts errors by them. A trace none of whose spans it sees does not exist for it. What a search
/// costs, and where it may stop, is not theirs alone (<see cref="TraceCursor"/>).</para>
///
/// <para><b>No search slot.</b> The Traces page takes none of the log store's slots, and neither do
/// these: a call holds one of the AI places and runs under the search time budget, as every AI
/// call does.</para>
/// </summary>
internal sealed class TraceTools
{
    private const string Stamp   = "yyyy-MM-dd HH:mm:ss";
    private const string StampMs = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>The most spans of one trace an answer reads; past it the trace is said to be cut.</summary>
    internal const int MaxTraceSpans = 10_000;

    /// <summary>The most recent spans traces_fields reads.</summary>
    internal const int FieldsSpans = 1_000;

    /// <summary>
    /// A profile of up to this many services is read service by service, each through the engine's
    /// service index; one of more is read across every service and narrowed to its own.
    /// </summary>
    private const int ServicesReadOneByOne = 8;

    private readonly ITraceProvider?        _traces;
    private readonly ITraceStatsProvider?   _stats;
    private readonly IServiceGraphProvider? _graph;
    private readonly ITraceSummaryProvider? _summaries;
    private readonly McpStore               _store;

    public TraceTools(IServiceProvider services, McpStore store)
    {
        _store = store;
        // Tracing can be switched off on a server (Ameto:Tracing:Enabled): then none of these is
        // registered, and the trace tools are neither offered nor run.
        _traces    = services.GetService<ITraceProvider>();
        _stats     = services.GetService<ITraceStatsProvider>();
        _graph     = services.GetService<IServiceGraphProvider>();
        _summaries = services.GetService<ITraceSummaryProvider>();
    }

    /// <summary>False when the server keeps no traces at all.</summary>
    public bool Enabled => _traces is not null;

    /// <summary>The trace store's state: closed once it has shut down, loading while it reads what it holds on disk.</summary>
    public QueryAvailability Availability => _traces?.Availability ?? QueryAvailability.Closed;

    /// <summary>
    /// Runs <paramref name="tool"/>. A filter the engine could not run to its end — a regular
    /// expression past its clock on one value, or a call's matches past their budget
    /// (<see cref="TraceQLMatchBudget"/>), wherever the tool evaluates it — is the filter's own fault,
    /// refused as a filter that does not parse is: an error for the AI, recorded as refused, and no
    /// failure of the server's to log (<see cref="Stopped"/>). Save a search that moved before it was
    /// stopped: it answers what it sent, with its cursor, and says why it is a part (<see cref="PageAsync"/>).
    /// </summary>
    public async Task<ToolResult> RunAsync(string tool, ToolCall call, CancellationToken ct)
    {
        try
        {
            return await (tool switch
            {
                BuiltInTools.TracesOverview => OverviewAsync(call, ct),
                BuiltInTools.TracesSearch   => SearchAsync(call, ct),
                BuiltInTools.TracesGet      => GetAsync(call, ct),
                BuiltInTools.TracesFields   => FieldsAsync(call, ct),
                _                           => Task.FromResult(ToolResult.Refused(RefusalKind.Input, $"There is no tool named '{tool}'.")),
            }).ConfigureAwait(false);
        }
        catch (TraceQLException e)
        {
            return ToolResult.Refused(RefusalKind.Input, Stopped(e, TraceGuard.ScopeHoldsPattern(call.Profile)), call.Str("filter"));
        }
    }

    /// <summary>
    /// The words of a refusal for a filter the engine stopped. The engine's own, which name the
    /// slowest pattern and say what to change, when every pattern that ran was the AI's; in general
    /// words when the profile's scope holds one (<see cref="TraceGuard.ScopeHoldsPattern"/>), since
    /// the pattern named may then be the scope's, which the profile is not shown.
    /// </summary>
    internal static string Stopped(TraceQLException e, bool scopeHoldsPattern) =>
        "The filter could not be run to its end: " + (scopeHoldsPattern
            ? "a regular expression ran longer than the server allows, and the search was stopped. Write the filter's patterns " +
              "without a counted repetition after .* or inside another one, or narrow it with conditions that need no pattern — " +
              "service, name, duration — so that fewer values are matched."
            : e.Message.TrimEnd('.') + ".");

    /// <summary>
    /// A line about the store's state, when it was not whole as the call began (<paramref name="before"/>)
    /// or is not as it ends: what an answer then lacks. Both, since a state read after the reads
    /// misses a load that ended under them, and one read before misses a fault that came after.
    /// Loading: older spans are still being read from disk. Degraded: the load is over, and a part of
    /// what the store holds could not be read — the words hold whether or not a later retry reads it.
    /// True when either was said: then no answer claims a window holds nothing.
    /// </summary>
    private bool NoteAvailability(StringBuilder sb, QueryAvailability before) => NoteAvailability(sb, before, Availability);

    internal static bool NoteAvailability(StringBuilder sb, QueryAvailability before, QueryAvailability after)
    {
        bool loading  = before == QueryAvailability.Loading  || after == QueryAvailability.Loading;
        bool degraded = before == QueryAvailability.Degraded || after == QueryAvailability.Degraded;
        if (loading)
            sb.Append("note: the trace store was still reading what it holds on disk, so older spans may be missing from this answer.\n");
        if (degraded)
            sb.Append("note: the trace store could not read a part of what it holds on disk, so spans may be missing from this answer.\n");
        return loading || degraded;
    }

    /// <summary>
    /// The first and the last instant, in Unix milliseconds, whose nanoseconds a span's time holds —
    /// a <see cref="long"/> count since 1970: 1677-09-21 00:12:43.146 and 2262-04-11 23:47:16.854 UTC.
    /// </summary>
    private const long FirstSpanMs = long.MinValue / 1_000_000L, LastSpanMs = long.MaxValue / 1_000_000L;

    /// <summary>True for an instant a span's time can be compared with: one whose nanoseconds a <see cref="long"/> holds.</summary>
    internal static bool InSpanTime(long ms) => ms is >= FirstSpanMs and <= LastSpanMs;

    /// <summary>
    /// A window a trace tool reads lies where a span's time can be told: past 2262-04-11 the
    /// nanoseconds of its ends wrap around, and the window read would be another one than the
    /// answer's head names. Refused, not narrowed: no span's time lies there.
    /// </summary>
    private static ToolResult? CheckSpanTimes(DateTimeOffset from, DateTimeOffset to) =>
        InSpanTime(from.ToUnixTimeMilliseconds()) && InSpanTime(to.ToUnixTimeMilliseconds())
            ? null
            : ToolResult.Refused(RefusalKind.Input,
                "'from' and 'to' must lie between 1677-09-21 and 2262-04-11 UTC: a span's time is a count of nanoseconds since 1970, " +
                "and no other time can be told.");

    private static ToolResult? CheckService(ToolCall call, out string? service)
    {
        service = call.Str("service");
        return service is not null && !FilterGuard.MaySee(call.Profile, service)
            ? ToolResult.Refused(RefusalKind.Scope, $"This profile does not see the service '{service}'.")
            : null;
    }

    /// <summary>
    /// A call whose time ran out before it had anything to show: a timed-out call, said to be one —
    /// never "not found", which nothing read can tell.
    /// </summary>
    private static ToolResult OutOfTime(string what) => new()
    {
        Text    = $"The call ran out of its time budget {what}. Call again: a busy trace store answers more slowly.",
        IsError = true,
        Status  = ToolResult.TimedOut,
    };

    // ── traces_overview ───────────────────────────────────────────────────────

    private async Task<ToolResult> OverviewAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckSpanTimes(from, to) is { } outOfRange) return outOfRange;
        if (CheckService(call, out string? service) is { } refused) return refused;

        var profile = call.Profile;
        bool Shown(string name) =>
            FilterGuard.MaySee(profile, name) && (service is null || name.Equals(service, StringComparison.OrdinalIgnoreCase));

        var state = Availability;
        TraceStatsRead? read = null;
        ServiceGraphDto? graph = null;
        TraceVolume? volume = null;
        try
        {
            // The spans that started in the window, by service, and what the read vouches for: each
            // span placed by its own start where the store can, a segment or a block of one counted
            // whole across an edge where it cannot, a part of the window it could not read — the
            // read the Traces page's statistics make (TraceStatsRead).
            if (_stats is not null) read = await _stats.GetWindowStatsAsync(from, to, ct).ConfigureAwait(false);
            if (_graph is not null) graph = await _graph.GetServiceGraphAsync(from, to, ct).ConfigureAwait(false);

            // The number of traces is counted over every service, so only a profile that sees them
            // all is told it — and the share of them with an error.
            if (_summaries is not null && profile.Services.Count == 0 && service is null)
                volume = await _summaries.GetTraceVolumeAsync(from, to, 1, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        var rows = (read?.Services ?? []).Where(s => Shown(s.ServiceName)).OrderByDescending(static s => s.SpanCount).ToList();
        long spans   = rows.Sum(static s => (long)s.SpanCount);
        long errors  = rows.Sum(static s => (long)s.ErrorCount);
        // How many of the spans counted for the services shown may have started outside the window:
        // the read's own figure is every service's, and a profile is told of the services it sees.
        long outside = rows.Sum(static s => (long)s.OutsideAtMost);

        // A call between two services is shown when the profile sees both: an edge to a service it
        // does not see would name that service, and its numbers are made of that service's spans.
        var edges = (graph?.Edges ?? []).Where(e => FilterGuard.MaySee(profile, e.From) && FilterGuard.MaySee(profile, e.To)
                                                  && (service is null || Shown(e.From) || Shown(e.To)))
                                         .OrderByDescending(static e => e.CallCount).ToList();

        // A call whose time ran out in the read of the window counted no span: its head shows no
        // count, and its answer says the spans were not counted — never "no spans", which only a
        // read can tell. A read that came back counts, whatever the time cut after it.
        bool uncounted = read is null && call.TimedOut();

        var sb = new StringBuilder(1_024);
        sb.Append("traces ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC (")
          .Append(TimeWindow.Describe(to - from)).Append(')');
        if (!uncounted)
            sb.Append(" · ").Append(spans).Append(spans == 1 ? " span" : " spans").Append(" · ").Append(errors).Append(" with an error");
        if (service is not null) sb.Append(" · ").Append(service);
        sb.Append('\n');
        if (volume is { TotalTraces: > 0 })
            sb.Append("traces: ").Append(volume.TotalTraces).Append(" · with an error: ")
              .Append(Percent(volume.ErrorTraces, volume.TotalTraces)).Append('\n');
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (profile.Services.Count > 0) sb.Append("note: only the services this profile sees are counted.\n");
        // The instants a span counted whole may have started between are the read's over every
        // service: said only to a profile that sees them all, as the number of traces is — to one
        // that sees some, they would tell when a span of a service it does not see may have started.
        if (read is not null) NoteSpanRead(sb, read, outside, bounds: profile.Services.Count == 0);
        // The engine adds up a stored segment's calls between services whole when it overlaps the
        // window — its .svcgraph sidecar cannot be cut —: a short window may say more than it held.
        // How much more is the time a segment covers: the hot tier is written after five minutes
        // with 500 spans (HotTierFlushAge), else after an hour (MaxHotAge), and compaction merges
        // segments older than an hour (CompactionMinAge) into ones that cover up to a day (the
        // 24 h window of SelectStreamingBatch and SelectCompactionBatch). Said when calls are shown.
        // The number of traces is not among them: it counts the traces that start in the window.
        if (edges.Count > 0)
            sb.Append("note: the calls from one service to another include whole stored segments that overlap the window, so they may hold calls from outside it: a segment holds a few minutes of a busy server's spans, up to an hour of a quiet server's, and up to a day once small segments are merged.\n");
        NoteAvailability(sb, state);
        if (call.TimedOut()) sb.Append("note: the overview ran out of its time budget; what is missing below was not counted. Narrow the window.\n");

        if (uncounted)
            sb.Append("The spans were not counted: the time ran out before the trace store had read the window.\n");
        else if (rows.Count == 0)
            sb.Append(read is { Unreadable: true } ? "No spans in the part of the window that was read.\n" : "No spans in this window.\n");
        else
        {
            var grid = new List<string?[]>(Math.Min(rows.Count, 30));
            foreach (var row in rows.Take(30))
                grid.Add([
                    row.ServiceName,
                    row.SpanCount.ToString(CultureInfo.InvariantCulture),
                    row.ErrorCount.ToString(CultureInfo.InvariantCulture),
                    Percent(row.ErrorCount, row.SpanCount),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.50, row.MinDurationNanos, row.MaxDurationNanos)),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.95, row.MinDurationNanos, row.MaxDurationNanos)),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.99, row.MinDurationNanos, row.MaxDurationNanos)),
                ]);
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["service", "spans", "errors", "error %", "p50", "p95", "p99"], grid);
            if (rows.Count > 30) sb.Append("… ").Append(rows.Count - 30).Append(" more services with fewer spans\n");
        }

        if (edges.Count > 0)
        {
            var grid = new List<string?[]>(Math.Min(edges.Count, 20));
            foreach (var edge in edges.Take(20))
                grid.Add([
                    edge.From, edge.To,
                    edge.CallCount.ToString(CultureInfo.InvariantCulture),
                    edge.ErrorCount.ToString(CultureInfo.InvariantCulture),
                    Ms(edge.P95Ms),
                ]);
            sb.Append("\ncalls between services\n");
            EventTable.WriteGrid(sb, ["caller", "callee", "calls", "errors", "p95"], grid);
            if (edges.Count > 20) sb.Append("… ").Append(edges.Count - 20).Append(" more\n");
        }

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : ToolResult.Ok,
            Events = rows.Count,
        };
    }

    /// <summary>
    /// What the counts by service vouch for, as the store's read of the window says
    /// (<see cref="TraceStatsRead"/>; the Traces page's statistics say the same, <c>spanRead</c>):
    /// that they are exact — each span counted started in the window, and the whole window was
    /// read —, or how many of the spans counted for the services shown (<paramref name="outside"/>)
    /// may have started outside it, and — when <paramref name="bounds"/>: the instants are the
    /// read's over every service — between which instants, and that a part of it could not be read,
    /// its spans not counted — but for a block an edge cuts whose spans would not read, or read and
    /// are not the ones its sidecar describes: that block is counted whole, its spans among those
    /// that may have started outside.
    /// </summary>
    private static void NoteSpanRead(StringBuilder sb, TraceStatsRead read, long outside, bool bounds)
    {
        if (outside == 0 && !read.Unreadable)
        {
            sb.Append("note: the counts by service are exact: each span counted started in the window, and the whole window was read.\n");
            return;
        }
        if (outside > 0)
        {
            sb.Append("note: up to ").Append(outside).Append(" of the spans counted by service may have started outside the window");
            // The earliest and the latest a counted span may have started, out to whole milliseconds,
            // when the store bounds both: long.MinValue and long.MaxValue are its "unbounded", and the
            // latter has no millisecond above it a span's time can hold (TryCeilToMillisecond).
            if (bounds && read.CoveredFromNano != long.MinValue && TryCeilToMillisecond(read.CoveredToNano, out var coveredTo))
            {
                long fromMs = Math.DivRem(read.CoveredFromNano, 1_000_000L, out long below) - (below < 0 ? 1 : 0);
                sb.Append(", between ")
                  .Append(DateTimeOffset.FromUnixTimeMilliseconds(fromMs).UtcDateTime.ToString(StampMs, CultureInfo.InvariantCulture))
                  .Append(" and ").Append(coveredTo.UtcDateTime.ToString(StampMs, CultureInfo.InvariantCulture)).Append(" UTC");
            }
            sb.Append(": the store counted a stored segment, or a block of one, whole across an edge of the window, where it could not place its spans one by one.\n");
        }
        if (read.Unreadable)
            sb.Append("note: a part of the window could not be read (a stored file lost or unreadable, or not yet loaded after a start): the spans there are missing from the counts by service, not estimated — but a stored block an edge of the window cuts, whose spans would not read or read other than the totals kept with it say, is counted whole, among the spans that may have started outside the window.\n");
    }

    // ── traces_search ─────────────────────────────────────────────────────────

    private async Task<ToolResult> SearchAsync(ToolCall call, CancellationToken ct)
    {
        // A call that goes on from a cursor reads the window the cursor was handed on in: an end
        // the call does not name is the cursor window's, and the times it names — the default
        // window's too — are resolved against the instant the search's first call was made, which
        // the cursor carries; not against this call's own, which would move the window from under
        // the cursor: the traces of the part that fell off its bottom would never come, and one
        // whose earliest match lay there would stand above the cursor, as if sent. So a call that
        // names only an earlier end, as the note of a stop advises, reads the cursor's window down
        // to its bottom. Either way the window is held to the profile's widest. A cursor that does
        // not parse is refused after the window and the filter, as before.
        string? asWritten = call.Str("filter");
        var  resume    = TraceCursor.Start;
        bool badCursor = call.Str("cursor") is { } rawCursor && !TraceCursor.TryParse(rawCursor, out resume);
        var  anchor    = DateTimeOffset.FromUnixTimeMilliseconds(resume.Frame?.AnchorMs ?? call.Now.ToUnixTimeMilliseconds());
        var  carried   = resume.Frame;
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), anchor, call.MaxWindow, TimeWindow.Default,
                carried is { } c1 ? DateTimeOffset.FromUnixTimeMilliseconds(c1.FromMs) : null,
                carried is { } c2 ? DateTimeOffset.FromUnixTimeMilliseconds(c2.ToMs) : null,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckSpanTimes(from, to) is { } outOfRange) return outOfRange;
        if (CheckService(call, out string? service) is { } refused) return refused;

        var policy   = call.TracesPolicy;
        var prepared = TraceGuard.Prepare(asWritten, policy, _store.Vault, call.Profile, service);
        if (prepared.Predicate is not { } predicate) return ToolResult.Refused(prepared.Kind, prepared.Error!, asWritten);
        if (badCursor)
            return ToolResult.Refused(RefusalKind.Input,
                "'cursor' is not a cursor from an earlier answer. Pass it exactly as the answer gave it, or leave it out to start again.", asWritten);
        // A cursor is a place in the order one search sends its traces in: under another filter
        // or service the traces above it are other ones, never read, and the answer would end
        // without a word of them.
        string print = TraceCursor.Print(asWritten, service);
        if (resume.Print is { } handedPrint && handedPrint != print)
            return ToolResult.Refused(RefusalKind.Input,
                "'cursor' was handed on by a search with another filter or service. Pass the filter and the service of the call that handed it on, " +
                "as they were, or leave the cursor out to start this search from its top.", asWritten);
        var frame = new TraceCursor.Frame(anchor.ToUnixTimeMilliseconds(), from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds());

        int limit = Math.Clamp(call.Int("limit") ?? 20, 1, call.MaxEvents);
        var state = Availability;
        // A filter on a service the profile does not see selects nothing: said without a read, so
        // that the store's spans of that service decide neither the answer nor how long it took.
        var found = prepared.SelectsNothing
            ? new Found([], [], null, resume.Skipped, resume.Unreadable, [], [], Stalled: null, CutRead: null, Cuts: [])
            : await PageAsync(predicate, from, to, resume, limit, call, ct).ConfigureAwait(false);

        // Rows into the answer in the order the pages gave them, until the budget is spent. Each is
        // masked as it is taken, so nothing is counted that was not sent.
        var stats = new MaskStats();
        var grid  = new List<string?[]>(found.Rows.Count);
        var shortRows = new List<string>();                // the rows shown whose read by id was short
        int used  = EventTable.HeaderCost;
        int shown = 0;
        bool trimmed = false;
        foreach (var hit in found.Rows)
        {
            var row = hit.Row;
            var own = new MaskStats(stats);
            string?[] cells =
            [
                row.TraceId,
                FormatNano(row.StartTimeUnixNano),
                Duration(row.DurationNanos),
                row.ServiceName,
                Truncate(EventTable.Cell(policy.MaskName(row.Name, row.ServiceName, own)), 80),
                StatusText(row.Status),
                row.SpanCount.ToString(CultureInfo.InvariantCulture),
                string.Join(", ", row.Services),
            ];
            int cost = 16;
            foreach (string? cell in cells) cost += (cell?.Length ?? 4) + 2;
            if (shown > 0 && used + cost > call.BudgetChars) { trimmed = true; break; }
            used += cost;
            grid.Add(cells);
            stats.Merge(own);
            if (hit.Short) shortRows.Add(row.TraceId);
            shown++;
        }

        // Where the next call goes on from: after the last row sent — where the boundary stood once
        // it was sent, which is that row's place and id: a row is placed no higher than the one
        // sent before it (PageAsync), and the boundary holds should one not be. A row the budget
        // cut is not sent, and the cursor stands above it. With it, the window this call read, and
        // whether an answer of the search so far named traces it does not hold (Found.Named), and
        // whether one named an instant it could not show whole (Found.Cuts). An answer names the
        // instants its rows reach: the boundary stood at each as the page cut it, and only goes
        // down — rows sent before a cut stand at or above it, rows sent after at or under it —, so
        // one the size budget cut above an instant names it not, and the next call meets it again.
        bool missing = resume.Missing || found.Named.Count > 0 || found.NamedAbove.Count > 0;
        var  cuts = trimmed ? found.Cuts.FindAll(at => at >= found.Marks[shown - 1].Nano) : found.Cuts;
        bool wentUnder = resume.Cut || cuts.Count > 0;
        string? next = (trimmed ? found.Marks[shown - 1] : found.Next) is { } mark
            ? TraceCursor.Format(mark, found.Skipped, found.Unreadable, missing, wentUnder, frame, print)
            : null;

        bool timedOut = call.TimedOut();
        var sb = new StringBuilder(used + 256);
        sb.Append(shown).Append(shown == 1 ? " trace" : " traces").Append(" · ")
          .Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC · newest first\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (resume.Frame is { } handed && (handed.FromMs != frame.FromMs || handed.ToMs != frame.ToMs))
            NoteOtherWindow(sb, handed, frame);
        bool storePartial = NoteAvailability(sb, state);
        if (timedOut) sb.Append("note: the search ran out of its time budget, so this is a part of the result. Narrow the window or the filter.\n");
        // The filter's matches ran past their budget, or one past its clock, once the call had moved
        // (PageAsync): what it sent stands, and the cursor goes on from there with a budget of its
        // own. A call that cannot move past the same place is refused in the same words (RunAsync);
        // the note says both, so the AI knows what the call it makes next can meet.
        if (found.Matched is { } matched)
            sb.Append("note: the search stopped before the end of the window, so this is a part of the result. ")
              .Append(Stopped(matched, TraceGuard.ScopeHoldsPattern(call.Profile)))
              .Append(" The call with the cursor below goes on with ")
              .Append(TraceQLMatchBudget.Limit.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture))
              .Append(" s of pattern matching of its own and is refused if it stops at the same place.\n");
        if (found.Unreadable)
            sb.Append("note: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n");
        if (found.Skipped)
            sb.Append("note: a part of the window was passed over by the scan; some traces in it may be missing from these results. Narrow the window to read it.\n");
        // The instants the largest page cut (PageAsync), every one this answer reached: the traces
        // of each the page met went out, and the search went on strictly below it. A window cannot
        // pass one — no window holds less than a millisecond —, a narrower filter can: fewer of its
        // spans match.
        if (cuts.Count == 1)
            sb.Append("note: more matching spans start at ").Append(FormatNano(cuts[0]))
              .Append(" UTC than the largest page reads — about 20 000 —, so traces with a matching span at that instant may be missing from these " +
                      "results; the search goes on below it. Narrow the filter, by service, status, duration or an attribute, to read them all.\n");
        else if (cuts.Count > 1)
        {
            sb.Append("note: more matching spans start than the largest page reads — about 20 000 — at each of ").Append(cuts.Count).Append(" instants: ");
            AppendInstants(sb, cuts);
            sb.Append(". Traces with a matching span at them may be missing from these results; the search goes on below each. " +
                      "Narrow the filter, by service, status, duration or an attribute, to read them all.\n");
        }
        // Said again by every later answer, whatever it meets itself: the cursor carries it.
        if (resume.Cut)
            sb.Append("note: an earlier answer of this search named one or more instants at which more matching spans start than the largest " +
                      "page reads; traces with a matching span at them may be missing from the results of this search.\n");
        if (found.Stalled is { } stall)
            // Why the last page could not move past, as its scan says (Asking): a crowd of matches —
            // more traces of one instant than the executor keeps, or more matching spans than the
            // scan hands over —, the scan's budget, spent before the walk got under the instant —
            // where those spans lie the page does not say: a part of the store the walk opens is read
            // whole, and may reach far under its top —, or a stored file the store could not read
            // just then, which holds its floor while the fault lasts. A window that ends a
            // millisecond before the instant passes a crowd and a spent budget: no page of it is
            // asked above its end. Not the file: a page meets it in every window that reaches into
            // its time, and stops at the file's top or at its own, the lower (Д1) — the first page
            // of a narrower window stops at that window's end. A later call passes the file once it
            // reads. A file the store cannot read at all holds no floor (Д1): the search reads on
            // under it, and the note above says that part apart.
            sb.Append("note: the search could not move past ").Append(FormatNano(stall.At)).Append(" UTC: ")
              .Append(stall.Cause switch
              {
                  SpanScanStop.Fault =>
                      "a stored file there could not be read just then. Call again.\n",
                  SpanScanStop.Budget =>
                      "the page spent its budget before it got under that instant: its filter was asked about some 100 000 spans of " +
                      "the services the search reads, matching or not. Narrow the filter by service, status or duration, which a page " +
                      "tests first and does not count, or the window to end at least a millisecond before it.\n",
                  _ =>
                      "within a millisecond of that instant lie more than 1 000 matching traces, or more than 10 000 matching spans — " +
                      "more than the largest page holds. Narrow the window to end at least a millisecond before it, or narrow the filter, " +
                      "so that fewer traces match there.\n",
              });
        // Met by a page, read by id, and not sent: the read returned none of the trace's matches in
        // the window, or it was short and placed the trace at or above the boundary (PageAsync).
        // The profile's own predicate found them, so their ids are its to see, as a trace whose
        // read the time budget cut is. Placed under the cursor the call began from, a trace is in
        // no answer of the search; at or above it, an earlier answer may have sent it.
        if (found.Named.Count > 0)
        {
            bool one = found.Named.Count == 1;
            sb.Append("note: ").Append(found.Named.Count)
              .Append(one ? " trace this search met is not in these results: " : " traces this search met are not in these results: ");
            AppendIds(sb, found.Named);
            sb.Append(one ? ". Its read by id came back without a span the search met, or empty — " : ". Their reads by id came back without a span the search met, or empty — ")
              .Append(ShortCauses)
              .Append(one ? ", which may have taken the trace. traces_get reads a trace by id, and called later may read it whole.\n"
                          : ", which may have taken a trace. traces_get reads a trace by id, and called later may read them whole.\n");
        }
        if (found.NamedAbove.Count > 0)
        {
            bool one = found.NamedAbove.Count == 1;
            sb.Append("note: ").Append(found.NamedAbove.Count)
              .Append(one ? " trace this search met where an earlier answer of it had reached may not be in its results: "
                          : " traces this search met where an earlier answer of it had reached may not be in its results: ");
            AppendIds(sb, found.NamedAbove);
            sb.Append(one ? ". Its read by id came back without a span the search met, or empty — " : ". Their reads by id came back without a span the search met, or empty — ")
              .Append(ShortCauses)
              .Append(one ? ", which may have taken the trace —, so whether an earlier answer sent it is not known; this one does not. " +
                            "traces_get reads a trace by id, and called later may read it whole.\n"
                          : ", which may have taken a trace —, so whether an earlier answer sent them is not known; this one does not. " +
                            "traces_get reads a trace by id, and called later may read them whole.\n");
        }
        if (resume.Missing)
            sb.Append("note: an earlier answer of this search named traces that may be missing from its results: their reads by id came back without a span the search met, or empty.\n");
        if (shortRows.Count > 0)
        {
            bool one = shortRows.Count == 1;
            sb.Append("note: ").Append(shortRows.Count).Append(one ? " of the rows below was read short by id: " : " of the rows below were read short by id: ");
            AppendIds(sb, shortRows);
            sb.Append(one ? ". Its read came back without a span the search met — " : ". Their reads came back without a span the search met — ")
              .Append(ShortCauses)
              .Append(one
                ? ". Its spans and services may be fewer than the trace has, it may stand out of order, and it may come again in a later answer.\n"
                : ". Their spans and services may be fewer than the traces have, they may stand out of order, and they may come again in a later answer.\n");
        }
        if (shown > 0)
        {
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["ref", "start (UTC)", "duration", "service", "name", "status", "spans", "services"], grid);
            // A row is the whole trace: every span of it in the window that the filter matches —
            // as far as its read by id returned them, which a note above says when it did not.
            sb.Append("(ref is the trace id for traces_get. Each trace is one row, made of all its spans in the window that the filter matches: " +
                      "spans counts them, services names their services, and start, duration, service and name are the root span's, " +
                      "or the earliest one's when the root does not match. Rows go newest first by that earliest span.");
            if (shortRows.Count > 0)
                sb.Append(" A row a note above says was read short is made of the spans its read returned, and stands no higher than where the search met it.");
            sb.Append(")\n");
        }

        sb.Append('\n');
        if (next is not null)
            sb.Append(trimmed ? "more: the answer reached its size budget. " : "more: ")
              .Append("call again with the same arguments and cursor=").Append(next).Append('\n');
        else if (timedOut)
            sb.Append(found.CutRead is { } cut
                // Each trace met is read whole, every span of it: one of very many spans can take
                // the whole budget, and a call that keeps meeting it first would never say why.
                // traces_get reads that trace with a call's whole budget and nothing else — the
                // same read: what it says of the trace is what that read gets to, and it says so
                // when it is cut too.
                ? $"The search did not get far enough to go on from: the time budget ran out while trace {cut} was read whole. Narrow the window or the filter; traces_get reads that trace alone.\n"
                : "The search did not get far enough to go on from; narrow the window or the filter.\n");
        else if (shown == 0 && resume.Nano is null)
            // Not "none in this window" over a window a note above says was not read whole, nor
            // "none" when a note above names traces that match.
            sb.Append(found.Named.Count + found.NamedAbove.Count > 0 ? "No other traces match " : "No traces match ")
              .Append(found.Stalled is not null || found.Skipped || found.Unreadable || cuts.Count > 0 || storePartial
                  ? "in the part of the window that was read.\n"
                  : "in this window.\n");
        else if (found.Stalled is not null)
            // Not "end of results": the window under where it stopped was not read.
            sb.Append("The search stopped at that instant: the window below it was not read.\n");
        else
            sb.Append("end of results\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = timedOut ? ToolResult.TimedOut : trimmed || found.Matched is not null ? ToolResult.Trimmed : ToolResult.Ok,
            Events = shown,
            Stats  = stats,
            Filter = asWritten,
        };
    }

    /// <summary>
    /// What a search's pages came to: the rows in order, with the boundary as it stood after each
    /// of them was sent (<see cref="Marks"/>: a call cut after one goes on from there), and where
    /// the next call goes on from; the traces a page met whose read by id left them unsent — none
    /// of their matches came back, or the read was short and placed them at or above the boundary —,
    /// in the order met: <see cref="Named"/>, placed under the cursor the call began from, are in no
    /// answer, and <see cref="NamedAbove"/>, placed at or above it, may be in an earlier one; where
    /// the search could not move past, if it stopped so; the trace whose read the time budget
    /// cut, when the call ran out of time before it moved; and the instants the largest page cut,
    /// each of which the call sent what it met of and went on below, highest first
    /// (<see cref="Cuts"/>); and what stopped the filter, when the engine could not run it to its end
    /// once the call had moved (<see cref="Matched"/>).
    /// </summary>
    private sealed record Found(
        List<Hit> Rows, List<TraceCursor.Mark> Marks, TraceCursor.Mark? Next, bool Skipped, bool Unreadable,
        List<string> Named, List<string> NamedAbove, Stall? Stalled, string? CutRead, List<long> Cuts)
    {
        /// <summary>
        /// The engine's stop of the filter — the call's matches past their budget, or one past its
        /// clock on one value — when it came after the call had moved: the rows sent stand, and the
        /// cursor goes on from where the call stopped — under the last row sent, or under a page
        /// read through without one (<see cref="PageAsync"/>). Null: the filter ran to the call's end.
        /// </summary>
        public TraceQLException? Matched { get; init; }
    }

    /// <summary>The most trace ids a note names; past them, how many more.</summary>
    private const int NamedIds = 5;

    /// <summary>
    /// Why a read by id comes back without a span a page met, or empty — both of the ways the
    /// search knows of; which one it was, the engine does not say.
    /// </summary>
    internal const string ShortCauses =
        "a stored file the read could not open, or a store that changed between the scan and the read: a merge, or retention";

    private static void AppendIds(StringBuilder sb, List<string> ids)
    {
        for (int i = 0; i < Math.Min(ids.Count, NamedIds); i++) sb.Append(i == 0 ? "" : ", ").Append(ids[i]);
        if (ids.Count > NamedIds) sb.Append(", and ").Append(ids.Count - NamedIds).Append(" more");
    }

    /// <summary>Instants, highest first, as many as a note names ids; past them, how many more, all lower.</summary>
    private static void AppendInstants(StringBuilder sb, List<long> instants)
    {
        for (int i = 0; i < Math.Min(instants.Count, NamedIds); i++) sb.Append(i == 0 ? "" : ", ").Append(FormatNano(instants[i]));
        sb.Append(" UTC");
        if (instants.Count > NamedIds) sb.Append(", and ").Append(instants.Count - NamedIds).Append(" more under them");
    }

    /// <summary>
    /// The note of a call that goes on from a cursor over another window than the one the cursor
    /// was handed on in (<paramref name="handed"/>). One that only ends earlier — as the note of a
    /// stop advises — loses nothing and sends nothing twice: a trace sent was placed above the
    /// cursor, and stands there still or lies wholly above this window's end; one not sent stands
    /// where it stood. Any other change may: a higher bottom moves a trace not sent above the cursor,
    /// a lower one moves a trace sent under it, and a later end adds traces above the cursor, unread.
    /// </summary>
    private static void NoteOtherWindow(StringBuilder sb, TraceCursor.Frame handed, TraceCursor.Frame frame)
    {
        sb.Append(frame.FromMs == handed.FromMs && frame.ToMs < handed.ToMs
                ? "note: this window ends before the one the cursor was handed on in, "
                : "note: this is not the window the cursor was handed on in, ")
          .Append(FormatNano(handed.FromMs * 1_000_000L)).Append(" … ").Append(FormatNano(handed.ToMs * 1_000_000L))
          .Append(frame.FromMs == handed.FromMs && frame.ToMs < handed.ToMs
                ? " UTC; the search goes on in this one.\n"
                : " UTC: the search goes on from the cursor over this one, so a trace with spans where the two differ may be left out " +
                  "of these results, or come again. Pass from and to as the call that handed it on did, to go on in that window, " +
                  "or leave the cursor out to search this one from its top.\n");
    }

    /// <summary>
    /// The instant a search could not move past, and what held the last page asked there, as its scan
    /// says (<see cref="TraceQueryPage.StoppedBy"/>, <see cref="Asking"/>): the limit of the largest
    /// page or the executor's cut of it — a crowd of matches —, its budget, or a stored file the store
    /// could not read just then, asked again once (<see cref="SpanScanStop.Fault"/>). The soft stop
    /// (<see cref="SpanScanStop.Time"/>) is never one: a search asks its pages without one, and its
    /// own time runs out as the call's. <see cref="SpanScanStop.None"/>: the instant is the last a
    /// span's time can hold, and no page is asked above it.
    /// </summary>
    private sealed record Stall(long At, SpanScanStop Cause);

    /// <summary>
    /// A trace as a search shows it: one row made of every span of it in the window that the
    /// predicate matches — read whole, by id, so that the row is the same whichever page meets the
    /// trace — and <see cref="Place"/>, the start of the earliest of them: where in the window the
    /// trace stands, which is what rows are ordered by and what the cursor counts by.
    /// <see cref="Short"/>: the read left out a span the page that met the trace met — it lacked the
    /// span of the page's row, returned fewer matches where the page's lay than the page counted,
    /// or placed the trace above where the page met it (<see cref="Meeting"/>, which names what is
    /// not seen) — or the same of what an earlier page of the call that read the trace met: the row
    /// is made of what the read returned, and the trace stands no higher than where the page met it
    /// (<see cref="PageAsync"/>).
    /// </summary>
    internal sealed record Hit(TraceRowDto Row, long Place, bool Short = false);

    /// <summary>
    /// Pages backwards through the window from <paramref name="resume"/> until <paramref name="limit"/>
    /// traces are sent, the window is read out, or the budget runs out. Each trace is sent once, as
    /// one row, in the order of its place (<see cref="Hit"/>), newest first, and the traces of one
    /// place by trace id, highest first — while a read by id gives every span a page met; one that
    /// leaves a span out is below.
    /// <list type="bullet">
    /// <item>A page of the executor is the set of traces it met, not rows to send: it groups only
    /// the spans it read. Each trace it meets is read whole (<see cref="ReadWholeAsync"/>), on each
    /// page that meets it until it is sent: a read holds for the page it was made for, since a span
    /// written before the next page can move the trace. Not read: a trace the page met no higher
    /// than its floor — it is placed there or under it, whatever its read says, and the next page
    /// reads it —, and the rows a call before this one sent, as far as the page tells without a read
    /// (<see cref="SentBefore"/>): a call that goes on from inside an instant crowded with traces
    /// sent there does not read them all again. Each of the rest costs a read, the ones of the
    /// cursor's instant not sent included.</item>
    /// <item>Where the page met a trace, at most: the executor gives a trace's row at its root's
    /// start — at the earliest of its spans on the page when the root is not among them — and its
    /// rows by the earliest span on the page of each, highest first. So it met no trace above the
    /// lowest start of the rows it gave up to that trace's own. A trace is placed no higher than
    /// that, whatever its read says: a read that places it higher left out the span the page met
    /// it by — a stored file the read could not open, or a store that changed —, and the page,
    /// which met it lower, has given the rows under that place before it. A read that lacks the span
    /// of the page's row, or returns fewer matches where the page's lay than the page counted, left
    /// one out too, wherever it places the trace: the page matched them by the same predicate, in a
    /// band of the window the read reads, and only a read short of them returns fewer there — save
    /// what <see cref="Meeting"/> names as not seen.</item>
    /// <item>A page settles its window down to its floor (<see cref="TraceQueryPage.ScanFloorNano"/>,
    /// an exclusive bound): a trace placed above the floor has its earliest matching span inside
    /// that band, so the page met it — every trace of that place did — and it is sent from this
    /// page. A trace placed at the floor or below it waits for the page whose band reaches its
    /// place, which meets it, since the span at its place matches. The executor's own cut keeps the
    /// groups whose earliest span on the page is highest and raises the floor to the last one kept,
    /// so a trace it drops is placed at the floor or below it.</item>
    /// <item>The boundary: every trace placed above it was sent — by this call, or by the calls
    /// before it whose cursor this one goes on from — and of those placed at exactly it, the ones
    /// whose id is the last one sent there or higher. It moves down to a row's place and id as the
    /// row is sent, and to the floor once a page is done; it is the cursor a call hands on. A row
    /// is sent only when nothing still to come on the page is placed as high — nothing is placed
    /// above where the page met it —, so the traces of one place are all at hand when the first of
    /// them is sent, and every row is placed no higher than the one sent before it. The boundary
    /// never moves up all the same, should one be.</item>
    /// <item>A read known to be short (<see cref="Hit.Short"/>) places the trace where its page met
    /// it, and that place need not be the one an earlier page gave it — that page met it with
    /// other rows. Placed under the boundary, the trace is sent, and the answer says its read was
    /// short: its row may be made of fewer spans than the trace has, stand out of order, and be one
    /// a call before sent higher. Placed at or above the boundary, whether a call before sent it is
    /// not known, and it is not sent: the boundary does not move up, and a call of one row would
    /// send it again, and hand on the same cursor, for ever. It is named instead
    /// (<see cref="Found.Named"/>), as is a trace whose read returned none of its matches in the
    /// window — met by the page, matching, and nothing to make a row of. Named under the cursor the
    /// call began from, a trace is in no answer of the search (<see cref="Found.Named"/>); at or
    /// above it, an earlier answer may have sent it (<see cref="Found.NamedAbove"/>) — save the one
    /// that cursor names, the last row an earlier answer sent, which is not named. A trace a page of
    /// the call met and did not send — read and placed under its floor, or short, or met no higher
    /// than its floor and not read — is read again by a later page that meets it lower, which holds
    /// the read to what every earlier page whose rows the call went through met of it as well: a
    /// span such a page met may lie above the band the later one reads, where its own meeting does
    /// not reach, and the row is short unless the read returns it. A page that could not move past
    /// the boundary is asked again before its rows are gone through (below), and holds no read to
    /// what it met. A read that leaves out a span no page met, placing the
    /// trace no higher than a page met it, is not known to be short, nor are the ones
    /// <see cref="Meeting"/> names: whether a read was whole is the engine's to say (its D5). With
    /// every read whole, no trace is sent short or named.</item>
    /// <item>A page is asked up to the millisecond above the boundary, over the window under it: the
    /// band it reads. When its floor is not below the boundary, it can send nothing, and the next page
    /// would be the same one. Its scan says what held it (<see cref="Asking"/>): its limit — more
    /// traces placed at the boundary's instant than the page kept, the executor cutting the groups of
    /// one instant by trace id and saying only where, or more matching spans there than the scan hands
    /// over —, and the page is asked again larger, up to <see cref="MaxPage"/> traces; a stored file
    /// that did not open just then, and it is asked again once; or its budget, which no page passes.
    /// What still holds it stops the search there (<see cref="Stall"/>) — save the boundary's instant
    /// cut by the largest page's scan (<see cref="TraceQueryPage.InstantCut"/>): more of its spans
    /// match than any page holds, about twice the scan's limit. The traces of it that page met go
    /// out, and the search goes on strictly below it: no page of the call is asked above the
    /// nanosecond under it, nor a page of a later call — the cursor says so — above the cursor's own
    /// nanosecond, since the millisecond above would take the instant in again. The answer says
    /// traces of that instant may be missing (<see cref="Found.CutAt"/>). A trace placed at a page's
    /// floor is not sent from that page: the page does not say whether its scan or its own cut of the
    /// traces put the floor there, and a scan hands over no span that starts at its floor, so a trace
    /// of that instant with a higher id may be one the page did not meet.</item>
    /// <item>A trace a page meets above the boundary that no call sent arrived, or moved, after its
    /// band was read — a span written between two pages — and is said to be passed over.</item>
    /// <item>Out of time, the call ends where the boundary stands: a trace whose read was cut is not
    /// sent, so no row is ever made of a part of its trace.</item>
    /// <item>The call's regular expressions match for <see cref="TraceQLMatchBudget.Limit"/> all
    /// together: its pages — a page asked again included — and its reads of whole traces charge one
    /// budget, so a slow pattern takes no more of a call than the Traces page gives a query. When the
    /// engine stops the filter — that budget spent, or one match past its clock — the call ends as it
    /// does out of time: where the boundary stands, with a cursor and the engine's words
    /// (<see cref="Found.Matched"/>), when it moved; refused in those words when it did not
    /// (<see cref="RunAsync"/>), so a place the filter cannot get past is never offered again. A call
    /// that goes on from the cursor has a budget of its own.</item>
    /// </list>
    /// </summary>
    private async Task<Found> PageAsync(
        SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to, TraceCursor.Position resume, int limit,
        ToolCall call, CancellationToken ct)
    {
        long fromNano = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long toNano   = to.ToUnixTimeMilliseconds() * 1_000_000L;

        // A cursor above the window — one from a call whose window ended later — reads from the
        // window's top: what lies above it was not asked for, and the trace it names is not here.
        var start = resume.Nano is { } nano && nano <= toNano ? new TraceCursor.Mark(nano, resume.Last) : new TraceCursor.Mark(toNano, null);

        var  boundary = start;
        bool skipped = resume.Skipped, unreadable = resume.Unreadable;
        Stall? stalled = null;
        string? cutRead = null;                            // the trace whose read the time budget cut
        var     cuts    = new List<long>();                // the instants the largest page cut, gone on below each, highest first
        var  asking = new Asking(Math.Clamp(limit + 10, 50, 200));
        // The highest nanosecond a page is asked up to. A page is asked up to the millisecond above
        // the boundary, and past an instant the largest page cuts that millisecond would take the
        // instant in again, and the same cut with it: once the search went on below one, no page of
        // this call is asked above the nanosecond under it, nor a page of a later call — its cursor
        // says so — above the cursor's own nanosecond, which may be that instant's: a later call
        // sends the traces of it the page meets that an earlier one did not.
        long below = resume.Cut ? start.Nano : long.MaxValue;

        var rows  = new List<Hit>(limit);
        var marks = new List<TraceCursor.Mark>(limit);     // the boundary once each row was sent
        var sent  = new HashSet<string>(StringComparer.Ordinal);
        // Met, matching, and not sent, their reads short or empty, in the order met: under the
        // cursor the call began from, and at or above it — where a call before may have sent them.
        // The set beside them keeps each trace named once.
        var named      = new List<string>();
        var namedAbove = new List<string>();
        var namedSet   = new HashSet<string>(StringComparer.Ordinal);
        // What each page of this call whose rows it went through met of a trace it read, or met no
        // higher than its floor and did not read — a page that could not move past the boundary is
        // asked again before its rows are gone through, and meets nothing here. Such a trace, not
        // sent — placed under the page's floor, short, or not read —, is read by a later page that
        // meets it lower, whose own meeting does not reach the spans the earlier pages met, above
        // its band: the read is held to their meetings too, and the row it sends is short unless it
        // returns what they met — left out from the first, or since.
        var metBefore  = new Dictionary<string, List<Meeting>>(StringComparer.Ordinal);
        // The call's one budget of matches: every page's, and every read's of a whole trace.
        var matches    = new TraceQLMatchBudget();
        if (boundary.Nano < fromNano) return Done();

        while (true)
        {
            if (call.TimedOut() || ct.IsCancellationRequested) return OutOfTime();
            if (!TryCeilToMillisecond(boundary.Nano, out var pageTo)) { stalled = new Stall(boundary.Nano, SpanScanStop.None); return Stopped(); }
            long top = Math.Min(pageTo.ToUnixTimeMilliseconds() * 1_000_000L, below);

            TraceQueryPage page;
            try
            {
                page = await TraceQLExecutor.ExecuteAsync(_traces!, predicate, fromNano, top, asking.Size, default, matches, ct)
                                            .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (call.TimedOut())
            {
                return OutOfTime();
            }
            catch (TraceQLException e) when (boundary != start)
            {
                return FilterStopped(e);
            }
            unreadable |= page.Unreadable;

            long floor  = page.ScanFloorNano;              // long.MinValue: the page read the window out
            bool capped = page.Capped;                     // what lies under the floor is still to read
            var  above  = boundary;                        // the boundary as the page began

            // A floor at the boundary or above it: the page can send nothing — a trace placed above
            // the floor is placed above the boundary, and was sent — and the next page, asked the
            // same way, would be this one. It is asked again as what held it says (Asking): larger
            // after its limit, the same once after a file that did not open just then; the call
            // keeps the size.
            if (floor >= above.Nano)
            {
                if (asking.Stuck(page.StoppedBy)) continue;
                // The boundary's own instant cut by the largest page (Д1): more of its spans match
                // than the scan keeps — about twice its limit —, and no page holds it whole. The
                // traces of it this page met go out, each read whole as any other, and the search
                // goes on strictly below it (below); the answer says traces of it may be missing.
                // Not an instant cut above the boundary — spans written there after a page passed
                // it —: going under it would move the boundary up, and a call that stopped then
                // would hand on a cursor above rows already sent. Nor one where a stored file that
                // did not open just then holds the page as high: its spans under the instant would
                // be passed without a word. The search stops there.
                if (!(page.InstantCut && page.StoppedBy == SpanScanStop.Limit && floor == above.Nano && floor == page.StopFloorNano))
                {
                    stalled = new Stall(above.Nano, page.StoppedBy);
                    return Stopped();
                }
                cuts.Add(floor);                           // each one: a call can meet several
                below = floor - 1;
                floor = below;                             // settled as far as a page settles it
            }
            asking.Moved();

            var ready = new List<Hit>();                   // met, placed above the floor and below the boundary, not sent
            long met  = long.MaxValue;                     // the highest a row the page gave so far was met at
            int  sentBefore = SentBefore(page, start);
            for (int i = 0; i < page.Rows.Count; i++)
            {
                // A trace is read whole on each page that meets it and has not sent it: what an
                // earlier page read of it holds for that page alone — a span written since can
                // have moved it (a page gives a trace one row, so one read a page). Not read: a
                // trace the page met no higher than its floor, which goes under it whatever its
                // read says, and a row a call before this one sent, by what the page says of it.
                var    row = page.Rows[i];
                string id  = row.TraceId;
                Hit?   hit = null;
                met = Math.Min(met, row.StartTimeUnixNano);
                if (met > floor && i > sentBefore && !sent.Contains(id) && TraceId.TryParseHex(id, out var traceId))
                {
                    try
                    {
                        // A read that leaves out a span the page met — a stored file the read
                        // could not open, or a store that changed between the scan and the read —
                        // is short (Meeting): the trace stands no higher than where the page met it.
                        var meeting = Meeting.Of(row, fromNano, top, met);
                        metBefore.TryGetValue(id, out var earlier);
                        hit = await ReadWholeAsync(traceId, predicate, matches, fromNano, toNano, meeting, earlier, ct).ConfigureAwait(false);
                        (earlier ?? (metBefore[id] = [])).Add(meeting);
                    }
                    catch (OperationCanceledException) when (call.TimedOut())
                    {
                        cutRead = id;
                        return OutOfTime();
                    }
                    catch (TraceQLException e) when (boundary != start)
                    {
                        // Not sent, as a read the time cut: no row is made of a part of a trace.
                        return FilterStopped(e);
                    }

                    // One that returns none of the trace's matches leaves nothing to make a row
                    // of: it is named.
                    if (hit is null) Name(id, met);
                }
                else if (met <= floor && i > sentBefore && !sent.Contains(id))
                {
                    // Met no higher than the floor, the trace is not read here: it goes under the floor
                    // whatever its read says, and waits for the page whose band reaches its place. That
                    // page may not reach the spans this one met — above its band —, and its read is
                    // held to them all the same.
                    if (!metBefore.TryGetValue(id, out var meetings)) metBefore[id] = meetings = [];
                    meetings.Add(Meeting.Of(row, fromNano, top, met));
                }

                // No hit and not named: not read.
                if (hit is not null)
                {
                    if (above.Covers(hit))
                    {
                        // At or above the boundary: sent by an earlier call — or by nobody, when it
                        // came after this call read its band. A short read does not say where an
                        // earlier call placed the trace; sent here, at a boundary that does not move
                        // up, it would come again on every call: it is named.
                        if (hit.Short) Name(id, hit.Place);
                        else if (!start.Covers(hit)) skipped = true;
                    }
                    else if (hit.Place > floor)
                    {
                        ready.Add(hit);
                    }
                }

                // Nothing still to come on this page is placed above where it was met, nor as high:
                // a trace placed there is sent with every other trace of its place.
                long next = i + 1 < page.Rows.Count ? Math.Min(met, page.Rows[i + 1].StartTimeUnixNano) : long.MinValue;
                while (Newest(ready, next) is { } send)
                {
                    rows.Add(send);
                    sent.Add(send.Row.TraceId);            // named by an earlier page, and sent since: no longer named (Unsent)
                    // The boundary only goes down. A row is placed no higher than one the page gave
                    // before it, so it never stands above the boundary; should it, the boundary
                    // stays where it is, and a call never hands on a cursor above a row it sent.
                    if (!boundary.Covers(send)) boundary = new TraceCursor.Mark(send.Place, send.Row.TraceId);
                    marks.Add(boundary);
                    if (rows.Count == limit)
                        return ready.Count > 0 || i + 1 < page.Rows.Count || capped ? WithCursor() : Done();
                }
            }

            // Every trace placed above the floor is sent now; the floor is below the boundary. Under
            // the window's bottom — the floor below an instant cut there — nothing is left to read.
            if (!capped || floor < fromNano) return Done();
            boundary = new TraceCursor.Mark(floor, null);
        }

        Found Done() => new(rows, marks, null, skipped, unreadable, Unsent(named), Unsent(namedAbove), stalled, null, cuts);

        Found WithCursor() => new(rows, marks, boundary, skipped, unreadable, Unsent(named), Unsent(namedAbove), stalled, null, cuts);

        // A stop hands on the boundary when the call sent rows — called again without it, the
        // search would send them again before it met the stop —, and nothing when it sent none:
        // a cursor there would only stop again, offered for ever.
        Found Stopped() => rows.Count > 0 ? WithCursor() : Done();

        // A cursor only when the call moved, so that a window that cannot be read in one budget is
        // not offered for ever; a call that did not move names the trace whose read the time ran
        // out in, if it was one — the profile's own predicate found it, so it is the profile's to see.
        Found OutOfTime() => boundary == start ? Done() with { CutRead = cutRead } : WithCursor();

        // The engine stopped the filter once the call had moved: the rows sent stand, the cursor is
        // where the boundary stands, and the call that goes on from it has a budget of its own. A
        // call that had not moved lets the stop through to RunAsync, a refusal: a cursor where it
        // began would only stop again, offered for ever.
        Found FilterStopped(TraceQLException e) => WithCursor() with { Matched = e };

        // A trace met no higher than `place` whose read left it unsent. The one the cursor the call
        // began from names — the last row an earlier answer sent — is in that answer, whatever its
        // read says now: it is not named. Of the rest, one placed at or above that cursor may be
        // in an earlier answer, and one under it is in none.
        void Name(string id, long place)
        {
            if (id == start.Last || !namedSet.Add(id)) return;
            (start.Covers(place, id) ? namedAbove : named).Add(id);
        }

        List<string> Unsent(List<string> ids) => ids.FindAll(id => !sent.Contains(id));
    }

    /// <summary>
    /// The most traces a page asks the executor for when a page cannot move past an instant — as
    /// many as <c>POST /api/traces/query</c> reads. Its scan hands over ten matching spans a trace,
    /// 10 000 (about 6 MB), and up to as many again of the instant it stops at.
    /// </summary>
    private const int MaxPage = 1000;

    /// <summary>
    /// How a search asks the executor for its pages, from the top of its window down: how many traces
    /// a page keeps, and whether a page that could not move was asked again as it was. A page whose
    /// floor is not under the boundary it was asked from settled nothing under it, and the next page,
    /// asked the same way, would be the same one; its scan says what held it
    /// (<see cref="TraceQueryPage.StoppedBy"/>), and so what may pass it (Д1):
    /// <list type="bullet">
    /// <item>Its limit: a crowd of matches. More traces placed at the boundary's instant than the page
    /// keeps — the executor cuts the traces of one instant by trace id, and says only where —, or more
    /// matching spans in the millisecond above the boundary, or at its instant, than its scan hands
    /// over: ten a trace the page keeps, and up to as many again of the instant it stops at, past which
    /// it cuts that instant (<see cref="TraceQueryPage.InstantCut"/>). The scan counts only the spans
    /// the filter selects, so a larger page holds more of them: it is asked again four times larger, up
    /// to <see cref="MaxPage"/> traces — three pages at most.</item>
    /// <item>A stored file that did not open just then — a merge handing it over, a mount that
    /// blinked —, which holds its floor while the fault lasts, whatever the page; the next read
    /// usually opens it, as the engine says: it is asked again once, as it was.</item>
    /// <item>Its budget: some 100 000 spans the filter was asked about — every span of the services
    /// the search reads, past the hints, matching or not —, which a larger page has no more of.
    /// Nothing passes it.</item>
    /// </list>
    /// <para>What still holds a page stops the search there, and the answer says which
    /// (<see cref="Stall"/>). A page is asked over the whole window under its top: a narrower band
    /// would pass nothing either. The scan reads the window from its top down, the newest first, every
    /// part of the store in one walk, so what stops a page — its limit, its budget, the executor's
    /// cut — is decided at the top, whatever the bottom; a file that could not open just then lies in
    /// every band that reaches the boundary; and a file that cannot be read at all holds no floor: the
    /// scan reads on under it, and says so. Neither the size nor the asking again goes into the
    /// cursor: a call that goes on starts at the first size, and pays them again when it meets the
    /// same stop.</para>
    /// </summary>
    private struct Asking(int size)
    {
        /// <summary>The traces a page keeps: grown, never shrunk, for the rest of the call.</summary>
        public int Size { get; private set; } = size;

        /// <summary>The page that could not move was asked again as it was; cleared once one moves.</summary>
        private bool _again;

        /// <summary>A page settled something under its boundary: the next that cannot move may be asked again.</summary>
        public void Moved() => _again = false;

        /// <summary>
        /// A page settled nothing under its boundary, held by <paramref name="cause"/>: true when the
        /// next one may pass — four times larger after its limit, up to <see cref="MaxPage"/>; as it
        /// was, once, after a file that did not open just then. False when nothing will: the largest
        /// page held by its limit, a file still shut, or the budget.
        /// </summary>
        public bool Stuck(SpanScanStop cause)
        {
            if (cause == SpanScanStop.Limit && Size < MaxPage)
            {
                Size = Math.Min(Size * 4, MaxPage);
                return true;
            }
            if (cause == SpanScanStop.Fault && !_again)
            {
                _again = true;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// The newest of <paramref name="ready"/> placed above <paramref name="bound"/>, taken out of it;
    /// null when none is. Of one place, the highest trace id: the order the cursor counts by.
    /// </summary>
    private static Hit? Newest(List<Hit> ready, long bound)
    {
        int best = -1;
        for (int i = 0; i < ready.Count; i++)
            if (ready[i].Place > bound && (best < 0 || TraceCursor.Before(ready[i], ready[best]))) best = i;
        if (best < 0) return null;
        var hit = ready[best];
        ready.RemoveAt(best);
        return hit;
    }

    /// <summary>
    /// The last of <paramref name="page"/>'s rows that a call before this one sent, by what the page
    /// says without a read, or -1. The executor gives the rows by the earliest of their spans it met,
    /// highest first, and those of one instant by trace id, highest first; a row of one span was met
    /// at its start. So when the cursor <paramref name="start"/> covers the start and id of such a
    /// row, every trace the page gives up to it was met at or above the cursor — and so was it by the
    /// last page of the call that handed the cursor on, which sent every trace it placed that high. A
    /// row of more spans than one was met no higher than its start: that says nothing of it.
    /// </summary>
    private static int SentBefore(TraceQueryPage page, TraceCursor.Mark start)
    {
        for (int i = page.Rows.Count - 1; i >= 0; i--)
            if (page.Rows[i].SpanCount == 1 && start.Covers(page.Rows[i].StartTimeUnixNano, page.Rows[i].TraceId)) return i;
        return -1;
    }

    /// <summary>
    /// One trace as a search row: of its spans in the window, those the predicate matches — the
    /// profile's scope among its terms — read whole, by id. The row is the root's when the root is
    /// among them, else the earliest one's; it counts them all and names their services; its place
    /// is the earliest one's start. Null when none matches: the read left out every match the page
    /// met, or the store no longer holds them.
    ///
    /// <para>Every span of the trace is read, however many, of every service: the engine hands a
    /// trace over whole, sorted by start, so the row and the place are the same on every page and
    /// in every call. That is the cost of a row, one read after another: the engine gathers a
    /// trace's stored spans before it hands over the first, so a trace of very many spans can take
    /// a call's whole budget — a read the budget cuts throws, the trace is not sent, and a call
    /// that moved nowhere names it. Its matches are charged to the call's one budget of them
    /// (<paramref name="matches"/>), as its pages' are: a read of many spans by a slow pattern
    /// spends it as a page would, and the engine's stop ends the read, unsent, and the call
    /// (<see cref="PageAsync"/>). A stored file the read cannot open leaves its spans out without
    /// a word from the engine, and so does a store that changed between the scan and the read. When
    /// they include a span the page met, the read is held to what the page met
    /// (<paramref name="meeting"/>) and is short (<see cref="Hit.Short"/>) when it lacks the span of
    /// the page's row, returns fewer matches where the page's lay than the page counted, or places
    /// the trace above where the page met it: under the boundary the row is made of the rest, stands
    /// no higher than the lowest start of the page's rows up to it, and is said to be short, and it
    /// may come again, lower, once the file reads; at or above the boundary, or with no match left to
    /// make a row of, the trace is named and not sent (<see cref="PageAsync"/>). Not known to be
    /// short: a read that leaves out only spans the page did not meet, and the ones
    /// <see cref="Meeting"/> names. Whether a read was whole, and a limit on what one read may take,
    /// are the engine's to give (its D5).</para>
    /// </summary>
    private async Task<Hit?> ReadWholeAsync(
        TraceId traceId, SpanPredicate predicate, TraceQLMatchBudget matches, long fromNano, long toNano, Meeting meeting,
        List<Meeting>? earlier, CancellationToken ct)
    {
        SpanRecord? earliest = null, root = null;
        int  count = 0;
        bool error = false;
        var  services = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var  tally    = new Tally(meeting);
        var  before   = earlier?.ConvertAll(static m => new Tally(m));
        await foreach (var span in _traces!.GetTraceAsync(traceId, ct).ConfigureAwait(false))
        {
            long at = span.StartTimeUnixNano;
            if (at < fromNano || at > toNano) continue;
            // THE CALL'S TIME, asked at every span, as the executor asks it: the engine gathers a
            // trace before it hands over the first span and asks nothing after, and a regular
            // expression inside its clock can still take long on each span of a large trace.
            ct.ThrowIfCancellationRequested();
            // Only a true match, as in the executor: a span that cannot answer is not one. Its
            // matches are timed against the call's budget, as a page's are; a pattern past its clock,
            // or the budget spent, throws (PageAsync).
            if (matches.Evaluate(predicate, span) != true) continue;
            count++;
            if (span.Status == SpanStatusCode.Error) error = true;
            services.Add(span.ServiceName);
            if (earliest is null || Before(span, earliest)) earliest = span;
            if (span.ParentSpanId.IsEmpty && (root is null || Before(span, root))) root = span;
            tally.Add(span);
            if (before is not null) foreach (var t in before) t.Add(span);
        }
        if (earliest is null) return null;

        var  shown = root ?? earliest;
        long place = earliest.StartTimeUnixNano;
        // Held to this page's meeting, and to those of the pages of the call that read the trace
        // before: a span one of them met may lie above the band this one read, where this page's own
        // count does not reach. Placed no higher than this page met it — where a read this page
        // holds places it anyway: an earlier page met the trace higher than this one did.
        bool whole = tally.Holds(place) && (before is null || before.TrueForAll(t => t.Holds(place)));
        return new Hit(new TraceRowDto
        {
            TraceId           = shown.TraceId.ToString(),
            SpanId            = shown.SpanId.ToString(),
            Name              = shown.Name,
            ServiceName       = shown.ServiceName,
            Services          = [.. services],
            Status            = error ? "Error" : shown.Status.ToString(),
            StartTimeUnixNano = shown.StartTimeUnixNano,
            DurationNanos     = shown.DurationNanos,
            SpanCount         = count,
        }, Math.Min(place, meeting.Met), Short: !whole);

        static bool Before(SpanRecord a, SpanRecord b) => a.StartTimeUnixNano != b.StartTimeUnixNano
            ? a.StartTimeUnixNano < b.StartTimeUnixNano
            : string.CompareOrdinal(a.SpanId.ToString(), b.SpanId.ToString()) < 0;
    }

    /// <summary>
    /// What the page that met a trace knows of it, for the trace's read by id to be held to: the
    /// span its row is of — the trace's root when the page read it, else the earliest of the
    /// trace's spans the page read —, how many of the trace's spans the page matched, the band the
    /// page read, both ends inclusive as the engine reads them, and the lowest start of the page's
    /// rows up to this one, which the page met the trace no higher than. A read that is whole
    /// returns every span the page met: the row's own, as many matches where the page's lay, and
    /// none placed higher than where the page met the trace. A read short of any of the three left
    /// out a span the page met (<see cref="Hit.Short"/>).
    /// <list type="bullet">
    /// <item>Where the page's spans of the trace lay. A row not of the root is of the earliest of
    /// them, so they lie from its start to the page's top; a trace is read only when every row up to
    /// its own starts above the page's floor, and the scan gives every match above its floor — so
    /// the page met every match of the trace in that range, and the count is exact. A row the page
    /// met no higher than its floor and did not read is a meeting all the same, kept for the page
    /// that reads the trace later: counted from the row's start, it is a lower bound then, not
    /// exact — the scan does not give every match under its floor —, and a read that is whole
    /// returns as many or more. A row of the root says only that the others lay in the band: the
    /// scan also gives spans under the page's floor when a stored file it could not open just then
    /// holds that floor above where the scan itself stopped
    /// (<see cref="TraceQueryPage.RetryAboveNano"/>), and counted from the floor, a read that is
    /// whole would count fewer than the page met and be called short. So a row of the root is
    /// counted over the band.</item>
    /// <item>What is not seen. For a row of the root: a read that left out a span the page met
    /// other than the root while the trace holds as many matches in the band that the page did not
    /// meet — under the page's floor, or at it —, none of them placing it higher than where the page
    /// met it. For any row: a read that left out a span the page met, other than the row's own,
    /// while matches of the trace written since the scan, in that range, made up for it, none of
    /// them placing it higher than where the page met it. And what a page of an earlier call met:
    /// the reads of the call after it are held to its own pages' meetings — it goes on from the
    /// cursor, and its pages read nothing above it. Seeing these is the engine's to give: whether a
    /// read was whole (its D5).</item>
    /// </list>
    /// </summary>
    private readonly record struct Meeting(SpanId? Shown, int Count, long RowStart, long BandFrom, long Top, long Met)
    {
        public static Meeting Of(TraceRowDto row, long bandFrom, long top, long met) => new(
            SpanId.TryParseHex(row.SpanId, out var id) && !id.IsEmpty ? id : null,
            row.SpanCount, row.StartTimeUnixNano, bandFrom, top, met);
    }

    /// <summary>A read's matches, as they bear on what one page met (<see cref="Meeting"/>).</summary>
    private sealed class Tally(Meeting meeting)
    {
        private int  _inBand, _fromRow;
        private bool _metShown, _shownIsRoot;

        public void Add(SpanRecord span)
        {
            long at = span.StartTimeUnixNano;
            if (at >= meeting.BandFrom && at <= meeting.Top) _inBand++;
            if (at >= meeting.RowStart && at <= meeting.Top) _fromRow++;
            if (meeting.Shown is { } shown && span.SpanId.Equals(shown))
            {
                _metShown    = true;
                _shownIsRoot = span.ParentSpanId.IsEmpty;
            }
        }

        /// <summary>
        /// True when the read returned what the page met: the span of its row, as many matches where
        /// the page's lay — from the row's start for a row not of the root, over the band for one of
        /// the root —, and none placing the trace, at <paramref name="place"/>, higher than where the
        /// page met it.
        /// </summary>
        public bool Holds(long place) =>
            place <= meeting.Met
            && (meeting.Shown is null ? _inBand >= meeting.Count : _metShown && (_shownIsRoot ? _inBand : _fromRow) >= meeting.Count);
    }

    /// <summary>The page the newest match is first looked for in: the size the TraceQL stream pages at.</summary>
    private const int NewestMatchPage = 200;

    /// <summary>
    /// The newest trace of the window with a span <paramref name="predicate"/> matches — or none,
    /// and whether that is known. One page of the executor is not the window: its scan stops at its
    /// budget of some 100 000 spans the filter is asked about, or at a stored file the store could not
    /// read just then, so a page without a row says nothing of what lies under its floor. Pages down
    /// the window as <see cref="PageAsync"/> does — a page that settles nothing is asked again as what
    /// held it says (<see cref="Asking"/>) —, until a row, a page that read its window out, or
    /// <paramref name="ct"/>. <c>Partial</c>: it stopped before the window was read — out of time, at
    /// an instant where the spans a page asks its filter about ran out, or at a file it could not read
    /// just then —, or a part of the window could not be read at all, and "none" is then no answer.
    /// Its pages are one query: their matches are timed against one <see cref="TraceQLMatchBudget"/>,
    /// <see cref="TraceQLMatchBudget.Limit"/> for all of them together.
    /// </summary>
    /// <exception cref="TraceQLException">The predicate could not be run to its end: a regular
    /// expression past its clock on one value, or the pages' matches past their budget — the query's
    /// fault, for the caller to say as it says a query that does not parse. A part is no answer here:
    /// nothing was found to show, and nothing goes on from where it stopped.</exception>
    internal static async Task<(TraceRowDto? Row, bool Partial)> NewestMatchAsync(
        ITraceProvider traces, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        long fromNano   = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long cursorNano = to.ToUnixTimeMilliseconds() * 1_000_000L;
        bool unreadable = false;
        var  asking     = new Asking(NewestMatchPage);
        var  matches    = new TraceQLMatchBudget();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryCeilToMillisecond(cursorNano, out var pageTo)) return (null, true);
                var page = await TraceQLExecutor.ExecuteAsync(
                    traces, predicate, fromNano, pageTo.ToUnixTimeMilliseconds() * 1_000_000L, asking.Size, default, matches, ct)
                    .ConfigureAwait(false);
                unreadable |= page.Unreadable;

                // Newest first, and every page above this one was read without a match.
                if (page.Rows.Count > 0) return (page.Rows[0], false);
                long floor = page.ScanFloorNano;
                if (floor < fromNano) return (null, unreadable);
                if (floor >= cursorNano)
                {
                    if (asking.Stuck(page.StoppedBy)) continue;
                    return (null, true);
                }
                asking.Moved();
                cursorNano = floor;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (null, true);
        }
    }

    /// <summary>
    /// The millisecond a page is asked up to: the lowest one the cursor does not sit above. By
    /// division — exact for an instant of either sign, with no sum that overflows at the last
    /// instant a span's time can hold, 2262-04-11 23:47:16.854 UTC —; false only past that
    /// instant's millisecond, whose nanoseconds a <see cref="long"/> cannot hold.
    /// </summary>
    internal static bool TryCeilToMillisecond(long nano, out DateTimeOffset ceiling)
    {
        long ms = nano / 1_000_000L;
        if (nano % 1_000_000L > 0) ms++;
        ceiling = default;
        if (ms > long.MaxValue / 1_000_000L) return false;
        ceiling = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    // ── traces_get ────────────────────────────────────────────────────────────

    /// <summary>
    /// Why a span asked for is not among those a read of its trace returned, when the read was not
    /// whole — the store not whole as the read began or by its end, or the trace cut at
    /// <see cref="MaxTraceSpans"/> —, and what can be done.
    /// </summary>
    private static string SpanNotRead(SpanId spanId, bool loading, bool degraded, bool cut)
    {
        var why = new List<string>(2);
        if (loading || degraded)
            why.Add(loading && degraded ? "the trace store was still reading what it holds on disk, and could not read a part of it"
                  : loading             ? "the trace store was still reading what it holds on disk"
                  :                       "the trace store could not read a part of what it holds on disk");
        if (cut)
            why.Add($"the trace has more spans than one answer reads, and only the first {MaxTraceSpans} by their start were read");
        var text = new StringBuilder(256)
            .Append("Span ").Append(spanId.ToString()).Append(" is not among the spans of this trace that this call read, and whether the trace ")
            .Append("holds it is not known: ").AppendJoin("; ", why).Append('.');
        if (loading)       text.Append(" Call again once the store has read what it holds.");
        else if (degraded) text.Append(" It may lie in the part the store could not read.");
        if (cut)           text.Append(" No answer reads more than ").Append(MaxTraceSpans).Append(" spans of one trace.");
        return text.ToString();
    }

    private async Task<ToolResult> GetAsync(ToolCall call, CancellationToken ct)
    {
        if (call.Str("trace") is not { } rawTrace || !TraceId.TryParseHex(rawTrace, out var traceId) || traceId.IsEmpty)
            return ToolResult.Refused(RefusalKind.Input,
                "'trace' is not a trace id. Pass 32 hex digits, as a traces_search row's ref or a log event's @tr gave it.");

        SpanId? only = null;
        if (call.Str("span") is { } rawSpan)
        {
            if (!SpanId.TryParseHex(rawSpan, out var parsed) || parsed.IsEmpty)
                return ToolResult.Refused(RefusalKind.Input, "'span' is not a span id. Pass 16 hex digits, as a traces_get line gave it.");
            only = parsed;
        }

        string mode = (call.Str("attributes") ?? "auto").ToLowerInvariant();
        if (mode is not ("auto" or "all" or "none"))
            return ToolResult.Refused(RefusalKind.Input, "'attributes' is one of auto, all and none.");

        var profile = call.Profile;
        var state   = Availability;
        var spans   = new List<SpanRecord>();
        bool cut    = false;
        try
        {
            await foreach (var span in _traces!.GetTraceAsync(traceId, ct).ConfigureAwait(false))
            {
                if (!FilterGuard.MaySee(profile, span.ServiceName)) continue;
                if (spans.Count == MaxTraceSpans) { cut = true; break; }
                spans.Add(span);
            }
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        // Out of time before a span the profile sees came: whether the trace is there is not known.
        // The same for a trace of other services and for none — what the call read is not said.
        if (spans.Count == 0 && call.TimedOut())
            return OutOfTime("before it read a span of this trace, so whether the trace is there is not known");

        // A store that said it was not whole while it was read — still loading what it holds on
        // disk, or unable to read a part of it — says nothing of a trace it did not find: the trace
        // may lie in what it had not read. Said so, and never "there is no such trace". A store that
        // settled a stored file as one no retry reads — damaged, gone, or of a newer format — says
        // it is whole all the same (Available), and whether a read missed such a file
        // is the engine's to say (its D5): the answer below says what is known — the trace is not
        // in what the store can read.
        var after = Availability;
        bool loading  = state == QueryAvailability.Loading  || after == QueryAvailability.Loading;
        bool degraded = state == QueryAvailability.Degraded || after == QueryAvailability.Degraded;
        if (spans.Count == 0 && (loading || degraded))
            return ToolResult.Refused(RefusalKind.Unavailable,
                (loading && degraded ? "The trace store was still reading what it holds on disk, and could not read a part of it"
                 : loading           ? "The trace store was still reading what it holds on disk"
                 :                     "The trace store could not read a part of what it holds on disk") +
                ", and no span of this trace that this profile sees was in what it read. Whether the trace is there is not known" +
                (loading ? ": call again once the store has read what it holds." : ": it may lie in the part the store could not read."));

        // A trace none of whose spans the profile sees is, to the profile, one that does not exist.
        if (spans.Count == 0)
            return ToolResult.Refused(RefusalKind.Scope,
                "There is no trace with this id among the traces this profile sees, in what the trace store can read. The id comes from a " +
                "traces_search row or a log event's @tr; the trace may also have passed its retention, or lie in a stored file the store " +
                "could not read — the server's log names such files.");

        var tree   = SpanTree.Build(spans);
        var policy = call.TracesPolicy;
        var stats  = new MaskStats();
        var sb     = new StringBuilder(4_096);

        // Every number from the visible spans: where the trace starts and ends, how many spans
        // it has and how many failed. A span the profile does not see adds nothing to any of them.
        long start = long.MaxValue, end = long.MinValue;
        int errorCount = 0;
        var services = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var span in spans)
        {
            start = Math.Min(start, span.StartTimeUnixNano);
            end   = Math.Max(end, span.StartTimeUnixNano + Math.Max(0, span.DurationNanos));
            if (span.Status == SpanStatusCode.Error) errorCount++;
            services.Add(span.ServiceName);
        }

        sb.Append("trace ").Append(traceId.ToString()).Append(" · ").Append(FormatNano(start)).Append(" UTC · ")
          .Append(Duration(end - start)).Append(" · ").Append(spans.Count).Append(spans.Count == 1 ? " span" : " spans");
        if (errorCount > 0) sb.Append(" (").Append(errorCount).Append(" with an error)");
        sb.Append(" · services: ").AppendJoin(", ", services).Append('\n');
        if (profile.Services.Count > 0) sb.Append("note: spans of services this profile does not see are not shown.\n");
        if (cut) sb.Append("note: the trace has more spans than one answer reads; the first ").Append(MaxTraceSpans).Append(" are below.\n");
        NoteAvailability(sb, state);

        int shownSpans;
        bool trimmed;
        if (only is { } spanId)
        {
            if (tree.Find(spanId) is not { } span)
            {
                if (call.TimedOut())
                    return OutOfTime($"before it reached span {spanId}, so whether the trace holds it is not known");
                // Not among the spans read, when the read was not whole — the store said it was
                // not, as the read began or by its end, or the trace has more spans than one answer
                // reads —: whether the trace holds the span is not known. Said so, and never "no
                // such span". Recorded as the store's when it was not whole, cut or not, and as the
                // answer's limit when the cut alone kept the span out: an alert rule on
                // `unavailable` watches the store, not a large trace.
                if (loading || degraded || cut)
                    return ToolResult.Refused(loading || degraded ? RefusalKind.Unavailable : RefusalKind.Limit,
                        SpanNotRead(spanId, loading, degraded, cut));
                return ToolResult.Refused(RefusalKind.Scope,
                    $"The trace has no span {spanId} among the spans this profile sees, in what the trace store can read. Span ids are the " +
                    "bracketed ones of a traces_get line; a span may also lie in a stored file the store could not read — the server's " +
                    "log names such files.");
            }
            sb.Append('\n');
            AppendSpanLine(sb, span, start, depth: 0, policy, stats);
            if (!span.ParentSpanId.IsEmpty && tree.Find(span.ParentSpanId) is not null)
                sb.Append("  parent ").Append(span.ParentSpanId.ToString()).Append('\n');
            int children = tree.ChildrenOf(span).Count;
            if (children > 0) sb.Append("  ").Append(children).Append(children == 1 ? " child span\n" : " child spans\n");
            trimmed = !AppendAttributes(sb, span, policy, stats, call.BudgetChars, indent: 2);
            shownSpans = 1;
        }
        else
        {
            sb.Append('\n');
            (shownSpans, trimmed) = WriteTree(sb, tree, start, mode, policy, stats, call.BudgetChars);
        }

        if (BuiltInTools.Find(BuiltInTools.Search) is { } logSearch && McpToolHost.OffersBuiltIn(profile, logSearch, call.Snapshot.Settings, McpSignals.Logs))
            sb.Append("\nlogs of this trace: logs_search with filter @tr = '").Append(traceId.ToString()).Append("'\n");
        if (call.TimedOut()) sb.Append("\nnote: the call ran out of its time budget; the trace above may be incomplete.\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : trimmed || cut ? ToolResult.Trimmed : ToolResult.Ok,
            Events = shownSpans,
            Stats  = stats,
        };
    }

    /// <summary>
    /// The tree, depth first, each span one line. Attributes: with <c>auto</c> the roots' and the
    /// failed spans' first and then the others' in order while the budget lasts; with <c>all</c>
    /// every span's in order while it lasts; with <c>none</c> no span's. The lines come first: a
    /// tree cut short says how many spans it left out, and how many of those failed.
    /// </summary>
    private static (int Shown, bool Trimmed) WriteTree(
        StringBuilder sb, SpanTree tree, long start, string mode, MaskingPolicy policy, MaskStats stats, int budget)
    {
        var order = tree.DepthFirst();
        var lines = new List<string>(Math.Min(order.Count, 256));
        var lineStats = new List<MaskStats>(lines.Capacity);
        int used = sb.Length;
        // A line is written — and the name in it masked — only while the lines fit: the first that
        // does not ends the walk, and the spans after it are only counted.
        for (int i = 0; i < order.Count; i++)
        {
            var line = new StringBuilder(160);
            var own  = new MaskStats(stats);
            AppendSpanLine(line, order[i].Span, start, order[i].Depth, policy, own);
            if (i > 0 && used + line.Length > budget) break;
            used += line.Length;
            lines.Add(line.ToString());
            lineStats.Add(own);
        }
        int fit = lines.Count;

        // Which of the spans shown get their attributes, in the order of who comes first.
        var blocks = new string?[fit];
        int dropped = 0;
        if (mode != "none")
        {
            IEnumerable<int> wanted = Enumerable.Range(0, fit);
            if (mode == "auto")
                wanted = wanted.OrderBy(i => order[i].Depth == 0 || order[i].Span.Status == SpanStatusCode.Error ? 0 : 1).ThenBy(static i => i);
            foreach (int i in wanted)
            {
                var own   = new MaskStats(stats);
                var block = new StringBuilder(256);
                AppendAttributes(block, order[i].Span, policy, own, int.MaxValue, indent: 2 * order[i].Depth + 4);
                if (block.Length == 0) continue;
                if (used + block.Length > budget) { dropped++; continue; }
                used += block.Length;
                blocks[i] = block.ToString();
                stats.Merge(own);
            }
        }

        int left = 0, leftWithError = 0;
        for (int i = 0; i < order.Count; i++)
        {
            if (i < fit)
            {
                sb.Append(lines[i]);
                stats.Merge(lineStats[i]);
                if (blocks[i] is { } block) sb.Append(block);
            }
            else
            {
                left++;
                if (order[i].Span.Status == SpanStatusCode.Error) leftWithError++;
            }
        }
        if (left > 0)
        {
            sb.Append("… ").Append(left).Append(left == 1 ? " more span" : " more spans");
            if (leftWithError > 0) sb.Append(" (").Append(leftWithError).Append(" with an error)");
            sb.Append(": the answer reached its size budget. Ask traces_get with 'span' for one of them.\n");
        }
        if (dropped > 0)
            sb.Append("(the attributes of ").Append(dropped).Append(dropped == 1 ? " span are" : " spans are")
              .Append(" left out for the size budget; traces_get with 'span' shows one span with all of its attributes)\n");
        return (fit, left > 0 || dropped > 0);
    }

    /// <summary>One span as a line: <c>[id] service kind +offset duration status: name</c>, indented by its depth.</summary>
    private static void AppendSpanLine(StringBuilder sb, SpanRecord span, long start, int depth, MaskingPolicy policy, MaskStats stats)
    {
        sb.Append(' ', 2 * depth)
          .Append('[').Append(span.SpanId.ToString()).Append("] ")
          .Append(span.ServiceName).Append(' ')
          .Append(KindText(span.Kind)).Append(" +")
          .Append(Duration(span.StartTimeUnixNano - start)).Append(' ')
          .Append(Duration(span.DurationNanos)).Append(' ')
          .Append(span.Status switch { SpanStatusCode.Error => "ERROR", SpanStatusCode.Ok => "ok", _ => "unset" })
          .Append(": ")
          .Append(Truncate(EventTable.Cell(policy.MaskName(span.Name, span.ServiceName, stats)), 160))
          .Append('\n');
    }

    /// <summary>
    /// A span's attributes, one per line, under the traces rules of its service. False when the
    /// budget cut them short. Read as the engine reads them: one value per key, the last copy's.
    /// </summary>
    private static bool AppendAttributes(StringBuilder sb, SpanRecord span, MaskingPolicy policy, MaskStats stats, int budget, int indent)
    {
        var entries = new List<SpanAttributeEntry>();
        if (!SpanAttributeReading.TryReadEffective(SpanAttributeReading.BlobOf(span), entries))
        {
            sb.Append(' ', indent).Append("(attributes unreadable)\n");
            return true;
        }
        foreach (var (name, value, _) in policy.MaskAttributes(entries, span.ServiceName, stats))
        {
            int before = sb.Length;
            sb.Append(' ', indent).Append(EventTable.Cell(name)).Append(" = ").Append(EventTable.Cell(value)).Append('\n');
            if (sb.Length > budget)
            {
                sb.Length = before;
                sb.Append(' ', indent).Append("… more attributes: the answer reached its size budget\n");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The visible spans of a trace as a tree. A span whose parent is not among them — a span of
    /// another service, one not yet arrived, one past retention — is the root of its own subtree.
    /// A parent link that loops is cut where the walk meets it again.
    /// </summary>
    private sealed class SpanTree
    {
        private readonly Dictionary<SpanId, SpanRecord> _byId = [];
        private readonly Dictionary<SpanId, List<SpanRecord>> _children = [];
        private readonly List<SpanRecord> _roots = [];
        private readonly List<SpanRecord> _all;

        private SpanTree(List<SpanRecord> spans) => _all = spans;

        public static SpanTree Build(List<SpanRecord> spans)
        {
            var tree = new SpanTree(spans);
            foreach (var span in spans) tree._byId.TryAdd(span.SpanId, span);
            foreach (var span in spans)
            {
                if (!ReferenceEquals(tree._byId[span.SpanId], span)) continue;   // a second copy of one id
                if (!span.ParentSpanId.IsEmpty && !span.ParentSpanId.Equals(span.SpanId) && tree._byId.ContainsKey(span.ParentSpanId))
                {
                    if (!tree._children.TryGetValue(span.ParentSpanId, out var list)) tree._children[span.ParentSpanId] = list = [];
                    list.Add(span);
                }
                else tree._roots.Add(span);
            }
            Comparison<SpanRecord> byStart = static (a, b) =>
            {
                int c = a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano);
                return c != 0 ? c : a.SpanId.RawValue.CompareTo(b.SpanId.RawValue);
            };
            tree._roots.Sort(byStart);
            foreach (var list in tree._children.Values) list.Sort(byStart);
            return tree;
        }

        public SpanRecord? Find(SpanId id) => _byId.GetValueOrDefault(id);

        public IReadOnlyList<SpanRecord> ChildrenOf(SpanRecord span) => _children.GetValueOrDefault(span.SpanId) ?? [];

        /// <summary>Every span once, depth first, with its depth; spans only a loop reaches come last, as roots.</summary>
        public List<(SpanRecord Span, int Depth)> DepthFirst()
        {
            var order   = new List<(SpanRecord, int)>(_byId.Count);
            var visited = new HashSet<SpanId>();
            var stack   = new Stack<(SpanRecord Span, int Depth)>();

            void Walk(SpanRecord root)
            {
                stack.Push((root, 0));
                while (stack.Count > 0)
                {
                    var (span, depth) = stack.Pop();
                    if (!visited.Add(span.SpanId)) continue;
                    order.Add((span, depth));
                    if (!_children.TryGetValue(span.SpanId, out var kids)) continue;
                    for (int i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], depth + 1));
                }
            }

            foreach (var root in _roots) Walk(root);
            foreach (var span in _all)
                if (ReferenceEquals(_byId[span.SpanId], span) && !visited.Contains(span.SpanId)) Walk(span);
            return order;
        }
    }

    // ── traces_fields ─────────────────────────────────────────────────────────

    private sealed class FieldInfo
    {
        /// <summary>The key the attribute is stored under: what the rules judge it by.</summary>
        public required string Key { get; init; }
        public int Count;
        public readonly SortedSet<string> Types = new(StringComparer.Ordinal);
        public readonly List<string> Examples = new(3);
    }

    private async Task<ToolResult> FieldsAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckSpanTimes(from, to) is { } outOfRange) return outOfRange;
        if (CheckService(call, out string? service) is { } refused) return refused;

        var profile = call.Profile;
        var policy  = call.TracesPolicy;
        var state   = Availability;
        var spans   = await RecentSpansAsync(profile, service, from, to, call, ct).ConfigureAwait(false);

        var stats    = new MaskStats();
        var fields   = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        var services = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var entries  = new List<SpanAttributeEntry>();
        int unreadable = 0;
        foreach (var span in spans)
        {
            services[span.ServiceName] = services.GetValueOrDefault(span.ServiceName) + 1;
            if (!SpanAttributeReading.TryReadEffective(SpanAttributeReading.BlobOf(span), entries)) { unreadable++; continue; }

            var types = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
            foreach (var entry in entries) types[entry.Key] = TypeName(entry.Value);

            HashSet<string>? sampled = null;
            foreach (var (name, cell, key) in policy.MaskAttributes(entries, span.ServiceName, new MaskStats(stats)))
            {
                if (!fields.TryGetValue(name, out var info)) fields[name] = info = new FieldInfo { Key = key };
                info.Count++;
                info.Types.Add(types[key]);
                if (info.Examples.Count >= 3) continue;
                string example = Truncate(EventTable.Cell(cell), 36);
                if (info.Examples.Contains(example)) continue;
                info.Examples.Add(example);
                (sampled ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
            }
            // What is counted as hidden is what this answer shows: the attributes an example was
            // taken from, and no others of the same span.
            if (sampled is not null) policy.MaskAttributes(entries, span.ServiceName, stats, sampled);
        }

        var sb = new StringBuilder();
        sb.Append("attributes in ").Append(spans.Count).Append(spans.Count == FieldsSpans ? " most recent spans" : " spans");
        if (service is not null) sb.Append(" of ").Append(service);
        sb.Append(" · ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (unreadable > 0) sb.Append("note: ").Append(unreadable).Append(unreadable == 1 ? " span's attributes" : " spans' attributes").Append(" could not be read.\n");
        NoteAvailability(sb, state);
        // Out of time, the spans read are a part of the window's, and none read is not "none there".
        bool timedOut = call.TimedOut();
        if (timedOut)
            sb.Append("note: the call ran out of its time budget; what is below comes from the spans read before it did. Narrow the window or name a service.\n");

        if (fields.Count == 0)
            sb.Append(spans.Count > 0 ? "No attributes on these spans.\n"
                      : timedOut       ? "No attributes: no span was read before the time ran out.\n"
                      :                  "No attributes: there are no spans in this window.\n");
        else
        {
            var ordered = fields.OrderByDescending(static f => f.Value.Count).ThenBy(static f => f.Key, StringComparer.Ordinal).ToList();
            var rows = new List<string?[]>(Math.Min(ordered.Count, 60));
            foreach (var (name, info) in ordered.Take(60))
            {
                string path = MaskingPolicy.AttributePath(info.Key);
                rows.Add([
                    name,
                    info.Count.ToString(CultureInfo.InvariantCulture),
                    string.Join('|', info.Types),
                    // As logs_fields marks a property, by the same two questions of the same policy.
                    !policy.HidesField(path, profile.Services) ? ""
                        : policy.HidesEverywhere(path, profile.Services) ? "= only" : "= only, no token",
                    string.Join(", ", info.Examples),
                ]);
            }
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["attribute", "spans", "type", "filter", "examples"], rows);
            if (ordered.Count > 60) sb.Append("… ").Append(ordered.Count - 60).Append(" rarer attributes not listed\n");
        }

        // The span's name is no attribute, and a rule on @name is the only thing that hides it.
        sb.Append("\nspan names: ").Append(
            !policy.HidesField(McpMaskRule.SpanName, profile.Services) ? "shown as stored, but for what the detectors hide"
            : policy.HidesEverywhere(McpMaskRule.SpanName, profile.Services) ? "hidden — name takes = and != only, a token too"
            : "hidden in some services — name takes = and != only, and not a token").Append('\n');

        if (services.Count > 0)
        {
            sb.Append("services in these spans: ");
            sb.AppendJoin(" · ", services.OrderByDescending(static s => s.Value).Select(static s => $"{s.Key} {s.Value}"));
            sb.Append('\n');
        }

        sb.Append('\n').Append(BuiltInTools.TraceQLReference);
        if (sb[^1] != '\n') sb.Append('\n');

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = timedOut ? ToolResult.TimedOut : ToolResult.Ok,
            Events = spans.Count,
            Stats  = stats,
        };
    }

    /// <summary>
    /// The most recent spans of the window that the profile sees, newest first. One service named,
    /// or a profile of a few: each read through the engine's service index. Otherwise one read
    /// across every service, of more than is wanted, narrowed to the profile's.
    /// </summary>
    private async Task<List<SpanRecord>> RecentSpansAsync(
        McpProfile profile, string? service, DateTimeOffset from, DateTimeOffset to, ToolCall call, CancellationToken ct)
    {
        IReadOnlyList<string?> asks =
            service is not null ? [service]
            : profile.Services.Count is > 0 and <= ServicesReadOneByOne ? [.. profile.Services]
            : [null];
        int each = asks.Count == 1 && asks[0] is null && profile.Services.Count > 0 ? FieldsSpans * 5 : FieldsSpans;

        var spans = new List<SpanRecord>();
        try
        {
            foreach (string? ask in asks)
                await foreach (var span in _traces!.SearchSpansAsync(from, to, serviceName: ask, limit: each, ct: ct).ConfigureAwait(false))
                    if (FilterGuard.MaySee(profile, span.ServiceName)) spans.Add(span);
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        spans.Sort(static (a, b) => b.StartTimeUnixNano.CompareTo(a.StartTimeUnixNano));
        if (spans.Count > FieldsSpans) spans.RemoveRange(FieldsSpans, spans.Count - FieldsSpans);
        return spans;
    }

    private static string TypeName(ReadOnlyMemory<byte> value)
    {
        var reader = new MessagePackReader(value);
        return reader.NextMessagePackType switch
        {
            MessagePackType.String  => "string",
            MessagePackType.Integer => "number",
            MessagePackType.Float   => "number",
            MessagePackType.Boolean => "bool",
            MessagePackType.Nil     => "null",
            MessagePackType.Array   => "array",
            MessagePackType.Map     => "object",
            _                       => "value",
        };
    }

    // ── Writing ───────────────────────────────────────────────────────────────

    internal static string Duration(long nanos)
    {
        if (nanos < 0) nanos = 0;
        var inv = CultureInfo.InvariantCulture;
        return nanos switch
        {
            < 1_000          => string.Create(inv, $"{nanos} ns"),
            < 1_000_000      => string.Create(inv, $"{nanos / 1_000.0:0.#} µs"),
            < 1_000_000_000  => string.Create(inv, $"{nanos / 1_000_000.0:0.#} ms"),
            < 60_000_000_000 => string.Create(inv, $"{nanos / 1_000_000_000.0:0.##} s"),
            _                => string.Create(inv, $"{nanos / 60_000_000_000.0:0.#} min"),
        };
    }

    private static string Ms(double ms) => Duration((long)Math.Round(ms * 1_000_000));

    private static string Percent(long part, long whole) =>
        whole <= 0 ? "0%" : string.Create(CultureInfo.InvariantCulture, $"{100.0 * part / whole:0.#}%");

    private static string FormatNano(long nano) =>
        DateTimeOffset.FromUnixTimeMilliseconds(nano / 1_000_000).UtcDateTime.ToString(StampMs, CultureInfo.InvariantCulture);

    private static string StatusText(string status) =>
        status.Equals("Error", StringComparison.OrdinalIgnoreCase) ? "ERROR" : status.ToLowerInvariant();

    private static string KindText(SpanKind kind) => kind switch
    {
        SpanKind.Server   => "server",
        SpanKind.Client   => "client",
        SpanKind.Producer => "producer",
        SpanKind.Consumer => "consumer",
        SpanKind.Internal => "internal",
        _                 => "span",
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}

/// <summary>
/// Where a <c>traces_search</c> call left off: the nanosecond the search reached — the place of the
/// last row it sent (its earliest matching span's start) or, when a page was done, the floor that
/// page stopped at: where its scan stopped, or the cut the executor made —
/// and, at a row, that row's trace: the traces of one place go out by trace id, highest first, so
/// every trace placed at that nanosecond with that id or a higher one was sent, and none with a
/// lower one. How many traces one instant may hold is not the cursor's to bound but a page's: a
/// page that cannot move past an instant is asked again larger, up to 1 000 traces
/// (TraceTools.MaxPage), and a millisecond that holds more stops the search, saying so. With it,
/// whether a page so far passed over part of the
/// window or met a part it could not read, and whether an answer so far named traces it may not
/// hold, each said once more by every later call, so that an answer never claims "end of results"
/// over a window it did not read without a word. Every trace placed above the nanosecond was sent,
/// named, or said to be passed over — a part of the window a page passed over (flag 1) —, and
/// none placed below it. And the window the search reads, with the instant its relative times were
/// resolved against (<see cref="Frame"/>): a call that goes on reads the same; and the print of
/// the filter and the service it searches with (<see cref="Print"/>): a call that goes on with
/// others is refused. Its parts, after <c>t1.</c> and split by dots: the nanosecond, the flags
/// (1 passed over, 2 unreadable, 4 named, 8 an instant cut — an answer named an instant the
/// largest page could not hold, the search goes on below it, and asks no page above the cursor's
/// own nanosecond since), the last trace id or nothing, the instant and the two ends of the window
/// in Unix milliseconds — each one a span's time can hold —, and the print.
///
/// <para>A page's floor is where its scan stopped — at its limit, the first match it did not hand
/// over; at its budget, the top of the next part of the store it would have read; or the top of a
/// stored file it could not open just then, no higher than the page's top — or the cut the executor
/// made. The top of a part of the store is the start of its newest span, whatever its service — a
/// stored file, and a block of the hot tier, hold the spans of every service written with them —,
/// so the instant a floor, a stop or a cursor names can be the start of a span of a service the
/// profile does not see, for a profile of one service too: an instant, never a value. The scan reads
/// the services the profile and the filter can select and no others (Д1,
/// <see cref="TraceGuard.Compose"/>): of a profile of one service, or a call narrowed to one, that
/// service; of a profile of several, those; of a profile of all, every service — and only their
/// spans count to a page's budget. And every trace a page meets is read whole, by id, every
/// service's spans of it: the time a search takes depends on spans the profile does not see
/// whatever its services. docs/MCP.md says so where it lists the limits.</para>
/// </summary>
internal static class TraceCursor
{
    private const string Prefix = "t1.";

    /// <summary>
    /// A point in the order a search sends traces in: an instant, and the last trace sent of those
    /// placed at it — none when the mark stands where a page's scan stopped.
    /// </summary>
    internal readonly record struct Mark(long Nano, string? Last)
    {
        /// <summary>True when <paramref name="hit"/> goes out no later than the mark: the search the mark is of sent it.</summary>
        public bool Covers(TraceTools.Hit hit) => Covers(hit.Place, hit.Row.TraceId);

        /// <summary>True when a trace placed at <paramref name="place"/>, of id <paramref name="traceId"/>, goes out no later than the mark.</summary>
        public bool Covers(long place, string traceId) =>
            place > Nano || (place == Nano && Last is not null && string.CompareOrdinal(traceId, Last) >= 0);
    }

    /// <summary>
    /// The window a search reads, in Unix milliseconds, and the instant its relative times were
    /// resolved against — the first call's: a call that goes on from the cursor resolves its own
    /// against it, so that the same arguments, or none, read the same window.
    /// </summary>
    internal readonly record struct Frame(long AnchorMs, long FromMs, long ToMs);

    /// <summary>
    /// Where a call goes on from, and what the calls before it said that every later answer says
    /// again: a part passed over, a part unreadable, traces named that no answer may hold, one or
    /// more instants an answer named, which the search could not show whole and goes on below —
    /// after which no page is asked above the cursor's own instant; the window it reads, and the
    /// print of the filter and the service it searched with.
    /// </summary>
    internal readonly record struct Position(
        long? Nano, string? Last, bool Skipped, bool Unreadable, bool Missing, bool Cut, Frame? Frame, string? Print);

    public static readonly Position Start = new(null, null, false, false, false, false, null, null);

    /// <summary>Of two traces, the one a search sends first: the higher place, and of one place the higher trace id.</summary>
    public static bool Before(TraceTools.Hit a, TraceTools.Hit b) =>
        a.Place != b.Place ? a.Place > b.Place : string.CompareOrdinal(a.Row.TraceId, b.Row.TraceId) > 0;

    public static string Format(Mark mark, bool skipped, bool unreadable, bool missing, bool cut, Frame frame, string print)
    {
        int flags = (skipped ? 1 : 0) | (unreadable ? 2 : 0) | (missing ? 4 : 0) | (cut ? 8 : 0);
        return string.Join('.',
            Prefix + mark.Nano.ToString(CultureInfo.InvariantCulture), flags.ToString(CultureInfo.InvariantCulture), mark.Last ?? "",
            frame.AnchorMs.ToString(CultureInfo.InvariantCulture), frame.FromMs.ToString(CultureInfo.InvariantCulture),
            frame.ToMs.ToString(CultureInfo.InvariantCulture), print);
    }

    public static bool TryParse(string text, out Position position)
    {
        position = Start;
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        string[] parts = text[Prefix.Length..].Split('.');
        if (parts.Length != 7
            || !long.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long nano)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int flags) || flags is < 0 or > 15
            || !TryParseMs(parts[3], out long anchorMs) || !TryParseMs(parts[4], out long fromMs) || !TryParseMs(parts[5], out long toMs)
            || fromMs > toMs
            || parts[6].Length != PrintLength || parts[6].AsSpan().ContainsAnyExcept("0123456789abcdef"))
            return false;

        string? last = null;
        if (parts[2].Length > 0)
        {
            if (parts[2].Length != 32 || !TraceId.TryParseHex(parts[2], out _)) return false;
            last = parts[2].ToLowerInvariant();
        }
        position = new Position(nano, last, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0,
            new Frame(anchorMs, fromMs, toMs), parts[6]);
        return true;
    }

    /// <summary>
    /// An instant a span's time can be compared with, in Unix milliseconds (<see cref="TraceTools.InSpanTime"/>):
    /// no window is read, and no time resolved, against one it cannot.
    /// </summary>
    private static bool TryParseMs(string text, out long ms) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ms) && TraceTools.InSpanTime(ms);

    private const int PrintLength = 8;

    /// <summary>
    /// The print of what a search searches with, as eight hex digits: the filter as the server
    /// reads it — its ends trimmed, in its braces — and the service as the call wrote it, in its own
    /// case (a call's arguments come with their ends trimmed). A cursor carries the print of its
    /// search, and a call that goes on from it with another filter or service is refused: the traces
    /// above the cursor are, for that search, other ones, and none of them was read. A filter written
    /// with other spaces inside, or a service in another case, has another print too, and is refused
    /// though it would find the same traces: the safe side, where a print shared by two searches
    /// would lose traces. The case is left as written because no change of case is the engine's on
    /// every server: it compares service names as <see cref="StringComparison.OrdinalIgnoreCase"/>
    /// does, which takes neither ſ for an s nor the Kelvin sign for a k, while an upper case makes an
    /// S of ſ, and a lower case a k of the Kelvin sign — and either may change with the host's
    /// Unicode data.
    /// <para>Each part goes in as its length, a colon and its characters: where a part ends is
    /// written, not taken from a character that no part holds — a filter and a service may hold
    /// any, a line break too —, so two searches never share a print by where their parts are cut.</para>
    /// </summary>
    public static string Print(string? filter, string? service)
    {
        string text = string.IsNullOrWhiteSpace(filter) ? "" : filter.Trim();
        if (text.Length > 0 && !text.StartsWith('{')) text = string.Concat("{ ", text, " }");
        uint hash = 2166136261;                                // FNV-1a, 32 bits: the same on every server and in every process
        hash = Part(hash, text);
        hash = Part(hash, service);
        return hash.ToString("x8", CultureInfo.InvariantCulture);

        static uint Part(uint hash, ReadOnlySpan<char> part)
        {
            Span<char> length = stackalloc char[10];
            part.Length.TryFormat(length, out int written, provider: CultureInfo.InvariantCulture);
            foreach (char c in length[..written]) hash = (hash ^ c) * 16777619;
            hash = (hash ^ ':') * 16777619;
            foreach (char c in part) hash = (hash ^ c) * 16777619;
            return hash;
        }
    }
}
