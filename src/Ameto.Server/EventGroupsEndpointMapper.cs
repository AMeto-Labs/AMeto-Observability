using System.Text.Json.Serialization;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

// ── Wire DTOs (source-generated JSON) ──────────────────────────────────────────

/// <summary>One message template of <c>GET /api/events/groups</c>.</summary>
internal sealed class EventGroupDto
{
    /// <summary>The message template, or its beginning (<see cref="TemplateCut"/>).</summary>
    public string   Template     { get; init; } = "";
    /// <summary>True when the template is longer than <see cref="Template"/> shows.</summary>
    public bool?    TemplateCut  { get; init; }
    public long     Count        { get; init; }
    /// <summary>The level most of the events have.</summary>
    public string   Level        { get; init; } = "";
    /// <summary>The services the events came from, the one with most events first.</summary>
    public string[] Services     { get; init; } = [];
    /// <summary>True when the events came from more services than <see cref="Services"/> names.</summary>
    public bool?    MoreServices { get; init; }
    /// <summary>
    /// When the server first saw the template (unix milliseconds), by its journal — which may be
    /// before the range. Of a template the journal does not hold, the earliest event counted.
    /// </summary>
    public long     FirstSeen    { get; init; }
    /// <summary>The latest event counted (unix milliseconds).</summary>
    public long     LastSeen     { get; init; }
    /// <summary>True when the journal first saw the template inside the range.</summary>
    public bool?    IsNew        { get; init; }
    /// <summary>The events of each bar of the range, the oldest bar first.</summary>
    public long[]   Trend        { get; init; } = [];
}

/// <summary>Response body for <c>GET /api/events/groups</c>.</summary>
internal sealed class EventGroupsResponse
{
    public string From { get; init; } = "";
    public string To   { get; init; } = "";
    /// <summary>The events counted, of every group.</summary>
    public long   Total      { get; init; }
    /// <summary>The groups that answer the request, of which <see cref="Rows"/> are the largest.</summary>
    public int    Groups     { get; init; }
    /// <summary>The groups of the filter and range: <see cref="Groups"/>, or under <c>newOnly</c> the ones it left out as well.</summary>
    public int    AllGroups  { get; init; }
    public EventGroupDto[] Rows { get; init; } = [];
    /// <summary>The groups <see cref="Rows"/> leaves out.</summary>
    public int    MoreGroups { get; init; }
    /// <summary>The events of the groups <see cref="Rows"/> leaves out.</summary>
    public long   MoreEvents { get; init; }
    /// <summary>
    /// The events that are in <see cref="Total"/> and in no group: their templates were past what
    /// one answer keeps apart. Absent when there are none.
    /// </summary>
    public long?  OtherEvents { get; init; }
    /// <summary>Since when (unix milliseconds) the server has kept when it first saw a template.</summary>
    public long   TrackedSince { get; init; }
    /// <summary>
    /// The start (unix milliseconds) of what was counted: every matching event from it to the end
    /// of the range is in the answer, and none before it is. The range's own start unless
    /// <see cref="Partial"/> says why not.
    /// </summary>
    public long   CountedFrom  { get; init; }
    /// <summary>Why the answer is not the whole of what was asked. Absent when it is.</summary>
    public string? Partial     { get; init; }
}

/// <summary>Reflection-free serialization metadata for the groups endpoint.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy   = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EventGroupsResponse))]
internal partial class EventGroupsJsonContext : JsonSerializerContext;

/// <summary>
/// The Groups view of the logs page: <c>GET /api/events/groups</c>, the events a filter matches
/// counted by their message template.
/// </summary>
public static class EventGroupsEndpointMapper
{
    /// <summary>The rows an answer has when the request does not say.</summary>
    public const int DefaultLimit = 200;

    /// <summary>The most rows an answer has.</summary>
    public const int MaxLimit = 1000;

    public static void MapEventGroupsEndpoints(this WebApplication app)
    {
        // Query parameters:
        //   filter  — the filter of the list, not an aggregation
        //   from    — ISO-8601 lower bound (inclusive; default a day before `to`)
        //   to      — ISO-8601 upper bound (inclusive; default now)
        //   limit   — rows in the answer, the largest groups first (default 200, at most 1000)
        //   newOnly — only the templates the server first saw inside the range
        //
        // The scan underneath is the ordinary one, read as 24 bars from the newest, so it is
        // guarded like a search: a slot and the search budget. A budget that ends before the range
        // does leaves the bars that were read whole — `partial`, with `countedFrom` at the oldest
        // of them — and one that ends before the first bar is the 504 of any query.
        app.MapGet("/api/events/groups", async (
            HttpContext    ctx,
            IQueryExecutor executor,
            StorageEngine  storage,
            QueryGuard     guard,
            ILoggerFactory loggerFactory,
            string?        filter  = null,
            string?        from    = null,
            string?        to      = null,
            int?           limit   = null,
            bool           newOnly = false) =>
        {
            if (!EndpointMapper.TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
                return Results.BadRequest(new { error = windowError });
            if (!EndpointMapper.TryCompileFilter(filter, out string? filterError))
                return Results.BadRequest(new { error = filterError });

            var toBound   = toUtc   ?? DateTimeOffset.UtcNow;
            var fromBound = fromUtc ?? QueryWindow.DayBefore(toBound);
            if (fromBound > toBound)
                return Results.BadRequest(new { error = "'from' is later than 'to'." });
            int rows = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return EndpointMapper.Refused(ctx);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                try
                {
                    var scan = new LogGroupScan(executor, filter, CompiledFilter.Compile(filter), fromBound, toBound);
                    await scan.RunAsync(deadline.Token);

                    switch (EndingOf(scan, deadline.TimedOut, guard.Timeout, out string? partial))
                    {
                        case GroupsEnding.ClientLeft: return Results.Empty;
                        case GroupsEnding.TimedOut:   return EndpointMapper.TimedOutJson(guard);
                    }

                    return Results.Json(
                        Answer(scan, storage.Templates, fromBound, toBound, rows, newOnly, partial),
                        EventGroupsJsonContext.Default.EventGroupsResponse);
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { return EndpointMapper.TimedOutJson(guard); }
                catch (OperationCanceledException) { return Results.Empty; }   // client left
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger(EndpointMapper.QueryLogCategory).LogError(ex, "Grouping failed");
                    return Results.Json(
                        new { error = "The grouping failed. See the server log for details." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);
    }

    /// <summary>How a run of the scan ends for its caller.</summary>
    internal enum GroupsEnding
    {
        /// <summary>There is an answer, whole or with a reason why it is not.</summary>
        Answer,
        /// <summary>The run was stopped and its budget had not ended: nobody is there to read an answer.</summary>
        ClientLeft,
        /// <summary>The budget ended before one bar was read whole: there is nothing to show.</summary>
        TimedOut,
    }

    /// <summary>
    /// What a finished run comes to, and for an answer that is not the whole of what was asked the
    /// reason, in the words the page shows. An answer that stopped before the range's start lacks
    /// events; one that reached it may still lack groups, and events only where the filter's pattern ran out of time.
    /// </summary>
    internal static GroupsEnding EndingOf(LogGroupScan scan, bool timedOut, TimeSpan budget, out string? partial)
    {
        partial = null;
        if (scan.CountedFromBar == 0)
        {
            partial =
                scan.HitGroupLimit ? string.Create(Invariant, $"More than {LogGroupScan.MaxGroups:N0} distinct messages — the rest are counted together.") :
                scan.HitStateLimit ? string.Create(Invariant, $"The messages take more than {LogGroupScan.MaxStateBytes / (1024 * 1024)} MB — the rest are counted together.") :
                null;
            if (scan.FilterReason is not null) partial = partial is null ? EndpointMapper.PatternRanOut : partial + AndRanOut();
            return GroupsEnding.Answer;
        }
        if (scan.HitScanLimit)
        {
            partial = string.Create(Invariant, $"More than {LogGroupScan.MaxScanned:N0} events matched — narrow the time range or the filter.") + AndRanOut();
            return GroupsEnding.Answer;
        }
        if (!timedOut) return GroupsEnding.ClientLeft;
        if (scan.CountedFromBar == scan.Bars) return GroupsEnding.TimedOut;

        partial = string.Create(Invariant, $"The count exceeded its {budget.TotalSeconds:0}s budget — narrow the time range or the filter.") + AndRanOut();
        return GroupsEnding.Answer;

        // The bars that were counted may lack events then.
        string AndRanOut() => scan.FilterReason is null ? "" : " " + EndpointMapper.PatternRanOut;
    }

    /// <summary>
    /// The scan's groups as the answer: each with what the journal says of its template, the largest
    /// first, cut to <paramref name="limit"/> rows with the rest summed.
    /// </summary>
    internal static EventGroupsResponse Answer(
        LogGroupScan scan, TemplateJournal journal,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, int limit, bool newOnly, string? partial)
    {
        long fromTicks = fromUtc.UtcTicks, toTicks = toUtc.UtcTicks;

        var all = new List<(LogGroup Group, long FirstSeen, bool IsNew)>(scan.GroupCount);
        foreach (var group in scan.Groups)
        {
            // New is the journal's word alone: a template it does not hold was first seen it cannot say when.
            bool known = journal.TryGetFirstSeen(group.Key, out long firstSeen);
            bool isNew = known && firstSeen >= fromTicks && firstSeen <= toTicks;
            if (newOnly && !isNew) continue;
            // The journal is told once a day; an event counted here may be earlier than what it was told.
            all.Add((group, known ? Math.Min(firstSeen, group.FirstTicks) : group.FirstTicks, isNew));
        }

        all.Sort(static (a, b) =>
        {
            int byCount = b.Group.Count.CompareTo(a.Group.Count);
            if (byCount != 0) return byCount;
            int byText = string.CompareOrdinal(a.Group.Template, b.Group.Template);
            return byText != 0 ? byText : a.Group.Key.CompareTo(b.Group.Key);
        });

        int shown = Math.Min(limit, all.Count);
        var rows  = new EventGroupDto[shown];
        for (int i = 0; i < shown; i++)
        {
            var (group, firstSeen, isNew) = all[i];
            rows[i] = new EventGroupDto
            {
                Template     = group.Template,
                TemplateCut  = group.TemplateCut ? true : null,
                Count        = group.Count,
                Level        = group.Level.ToSeqString(),
                Services     = [.. group.Services],
                MoreServices = group.MoreServices ? true : null,
                FirstSeen    = UnixMs(firstSeen),
                LastSeen     = UnixMs(group.LastTicks),
                IsNew        = isNew ? true : null,
                Trend        = group.Trend,
            };
        }

        long moreEvents = 0;
        for (int i = shown; i < all.Count; i++) moreEvents += all[i].Group.Count;

        return new EventGroupsResponse
        {
            From         = fromUtc.ToString("O"),
            To           = toUtc.ToString("O"),
            Total        = scan.Total,
            Groups       = all.Count,
            AllGroups    = scan.GroupCount,
            Rows         = rows,
            MoreGroups   = all.Count - shown,
            MoreEvents   = moreEvents,
            OtherEvents  = scan.OtherEvents > 0 ? scan.OtherEvents : null,
            TrackedSince = journal.TrackedSince.ToUnixTimeMilliseconds(),
            CountedFrom  = scan.BarStart(scan.CountedFromBar).ToUnixTimeMilliseconds(),
            Partial      = partial,
        };
    }

    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

    private static long UnixMs(long utcTicks) => (utcTicks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
}
