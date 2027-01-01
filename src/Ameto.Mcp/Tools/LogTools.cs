using System.Globalization;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Mcp.Tools;

/// <summary>Why a call was refused: what the record of calls sorts its refusals by.</summary>
internal enum RefusalKind : byte
{
    /// <summary>Not a refusal.</summary>
    None = 0,
    /// <summary>The arguments: a filter that does not parse, an unknown parameter, a bad cursor, time or reference.</summary>
    Input,
    /// <summary>A limit: the profile's calls per minute, the AI searches at once, the server's search slots, the spans one answer reads of a trace.</summary>
    Limit,
    /// <summary>The masking rules: a hidden field asked about in a way that would spell it out, or a token nobody was given.</summary>
    Masking,
    /// <summary>What the profile may reach: a tool it is not offered, a service, an event, a trace or a span it does not see.</summary>
    Scope,
    /// <summary>
    /// The store is not there to be read: the log store, or for a trace tool the trace store, has
    /// shut down — or, for a trace tool, the trace store was not whole while the call read it (still
    /// reading what it holds on disk, or unable to read a part of it), and what the call asked for
    /// was not in what it read.
    /// </summary>
    Unavailable,
}

/// <summary>What a tool call came to: the text for the AI, and the figures for the audit record.</summary>
internal sealed class ToolResult
{
    public const string Ok = "OK", Trimmed = "Trimmed", RefusedStatus = "Refused", TimedOut = "Timed out", Failed = "Failed";

    public required string Text { get; init; }
    public bool      IsError { get; init; }
    public string    Status  { get; init; } = Ok;
    public int       Events  { get; init; }
    public MaskStats Stats   { get; init; } = new();

    /// <summary>
    /// The filter the call asked with, AS WRITTEN: for a published tool, its template with the
    /// call's arguments bound in. A token in it is still a token — the text the engine ran,
    /// with the value in the token's place, is never kept.
    /// </summary>
    public string? Filter { get; init; }

    /// <summary>What the call saved for people — <c>query “Slow payments”</c> — or null for one that saved nothing.</summary>
    public string? Saved { get; init; }

    /// <summary>Why the call was refused; <see cref="RefusalKind.None"/> for a call that ran.</summary>
    public RefusalKind Refusal { get; init; }

    /// <summary>
    /// A call that was not run, with the sentence that tells the AI what to change — and, when
    /// it is about a filter, the filter as it was written.
    /// </summary>
    public static ToolResult Refused(RefusalKind kind, string why, string? filter = null) =>
        new() { Text = why, IsError = true, Status = RefusedStatus, Refusal = kind, Filter = filter };
}

/// <summary>One tool call: who makes it, under which rules, with which arguments.</summary>
internal sealed class ToolCall
{
    public required McpProfile  Profile  { get; init; }
    public required McpSnapshot Snapshot { get; init; }
    public required IReadOnlyDictionary<string, JsonElement> Args { get; init; }
    public required DateTimeOffset Now { get; init; }

    /// <summary>True once the call's time budget has run out: what it has found so far is a part.</summary>
    public required Func<bool> TimedOut { get; init; }

    /// <summary>The client has gone away: nobody reads the answer. The token a tool is run with is cancelled then too, and when the time budget runs out.</summary>
    public CancellationToken Gone { get; init; }

    /// <summary>Whether <see cref="BuiltInTools.Query"/> may read spans in this call (<see cref="McpToolHost.MayQuerySpans"/>).</summary>
    public bool MayQuerySpans { get; init; }

    /// <summary>Whether the profile reads the logs by any tool: what a query over events may be saved by (<see cref="McpToolHost.ReadsLogs"/>).</summary>
    public bool ReadsLogs { get; init; }

    /// <summary>Whether the profile reads metrics: what a rule over them may be read and proposed by.</summary>
    public bool ReadsMetrics { get; init; }

    public MaskingPolicy Policy    => Snapshot.PolicyFor(Profile);

    /// <summary>The policy of the traces rules: the hiding rules that apply to traces, and the span name's own.</summary>
    public MaskingPolicy TracesPolicy => Snapshot.PolicyFor(Profile, McpSignals.Traces);

    /// <summary>The policy of the rules for metrics: what it hides is the values of their labels.</summary>
    public MaskingPolicy MetricsPolicy => Snapshot.PolicyFor(Profile, McpSignals.Metrics);

    public int           MaxEvents => Math.Min(Profile.MaxEvents, Snapshot.Settings.MaxEvents);
    public TimeSpan      MaxWindow => TimeSpan.FromMinutes(Math.Min(Profile.MaxWindowMinutes, Snapshot.Settings.MaxWindowMinutes));

    /// <summary>The answer's size in characters; about three to a token for this kind of text.</summary>
    public int BudgetChars => Snapshot.Settings.ResponseBudgetTokens * 3;

    // A model does not always send the JSON type the schema names: numbers arrive as strings,
    // a one-item list as a bare string. Read what was plainly meant.

    public string? Str(string name)
    {
        if (!Args.TryGetValue(name, out var value)) return null;
        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public int? Int(string name)
    {
        if (!Args.TryGetValue(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetInt32(out int n) ? n : null;
        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : null;
    }

    public bool? Bool(string name)
    {
        if (!Args.TryGetValue(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True  => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool b) => b,
            _ => null,
        };
    }

    public List<string>? Strings(string name)
    {
        if (!Args.TryGetValue(name, out var value)) return null;
        var list = new List<string>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())) list.Add(item.GetString()!.Trim());
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            foreach (string part in value.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                list.Add(part);
        }
        return list.Count == 0 ? null : list;
    }
}

/// <summary>
/// The built-in log tools. Each reads through the ordinary query executor — the same
/// filters, indexes and tier merge as the Logs page — and differs from the page only in what it
/// does with the result: narrows it to what the profile may see, hides what the rules hide, and
/// writes it in as few characters as carry the meaning.
/// </summary>
/// <param name="spans">Where a query's spans come from; null, as <paramref name="traces"/>, on a server with tracing switched off.</param>
internal sealed class LogTools(
    IQueryExecutor executor, StorageEngine storage, McpStore store, ISpanSource? spans = null, Ameto.Tracing.ITraceProvider? traces = null)
{
    private const string Stamp = "yyyy-MM-dd HH:mm:ss";

    /// <summary>An instant to the millisecond: where two windows a call compares differ by less than a second.</summary>
    private const string Instant = "yyyy-MM-dd HH:mm:ss.fff";

    public Task<ToolResult> RunAsync(string tool, ToolCall call, CancellationToken ct) => tool switch
    {
        BuiltInTools.Overview  => OverviewAsync(call, ct),
        BuiltInTools.Search    => SearchAsync(call, ct),
        BuiltInTools.Aggregate => AggregateAsync(call, ct),
        BuiltInTools.Query     => new QueryTool(executor, storage, store, spans, traces).RunAsync(call, ct),
        BuiltInTools.Context   => ContextAsync(call, ct),
        BuiltInTools.Fields    => FieldsAsync(call, ct),
        _                      => Task.FromResult(ToolResult.Refused(RefusalKind.Input, $"There is no tool named '{tool}'.")),
    };

    // ── logs_search ───────────────────────────────────────────────────────────

    /// <summary>A search worked out and ready to run: what to ask the executor, and how to write the answer.</summary>
    private sealed record SearchSpec
    {
        public string?             Filter      { get; init; }

        /// <summary>The filter before tokens became values and the profile's scope was joined: what the audit keeps.</summary>
        public string?             AsWritten   { get; init; }
        public HashSet<LogLevel>?  Levels      { get; init; }
        public HashSet<string>?    Fields      { get; init; }
        public int                 Limit       { get; init; }
        public bool                OldestFirst { get; init; }
        public long?               AfterTicks  { get; init; }
        public EventId?            AfterId     { get; init; }
        public DateTimeOffset      From        { get; init; }
        public DateTimeOffset      To          { get; init; }
        public string?             WindowNote  { get; init; }

        /// <summary>The window this call reads, with the instant its relative times were resolved against: what its cursor carries on.</summary>
        public SearchCursor.Frame  Frame       { get; init; }

        /// <summary>The window the cursor this call goes on from was handed on in, when it carries one.</summary>
        public SearchCursor.Frame? Handed      { get; init; }

        /// <summary>The print of what this search searches with (<see cref="SearchCursor.Print"/>): what its cursor carries on.</summary>
        public required string     Print       { get; init; }
    }

    /// <summary>
    /// A cursor as a call passed it — where to go on from, the window it was handed on in and the
    /// print of the search that handed it on, when it carries them — or one that is not a cursor.
    /// </summary>
    private readonly record struct Resume(bool Bad, long? AfterTicks, EventId? AfterId, SearchCursor.Frame? Frame, string? Print);

    private static Resume ReadCursor(ToolCall call) =>
        call.Str("cursor") is not { } raw ? default
      : SearchCursor.TryParse(raw, out long ticks, out ulong id, out var frame, out string? print)
            ? new Resume(false, ticks, new EventId(id), frame, print)
            : new Resume(true, null, null, null, null);

    private static ToolResult BadCursor() =>
        ToolResult.Refused(RefusalKind.Input, "'cursor' is not a cursor from an earlier answer. Pass it exactly as the answer gave it, or leave it out to start again.");

    /// <summary>
    /// A cursor is a place in the order one search sends its events in: a call that went on from it
    /// with another filter, service, levels or order would read past it the events of another
    /// search, none of which any call read, and end over them without a word. Refused — unless the
    /// cursor is one of two parts, which carries no print and goes on as in the releases before this one.
    /// The refusal says what the tool it was passed to takes: <c>logs_search</c> takes the four; a
    /// published tool (<paramref name="tool"/>) takes the values of its parameters and never its
    /// filter or its order, which are its definition's, and one with no parameters takes nothing
    /// that could set the search right.
    /// </summary>
    private static ToolResult? OtherSearch(Resume resume, string print, McpPublishedTool? tool = null) =>
        resume.Print is { } handed && handed != print
            ? ToolResult.Refused(RefusalKind.Input, tool is null
                ? "'cursor' was handed on by a search with another filter, service, levels or order. Pass them as the call that handed it on did, " +
                  "or leave the cursor out to start this search from its top."
                : tool.Parameters.Count > 0
                    ? $"'cursor' was handed on by another search: a call of {tool.Name} with other values, a call of {tool.Name} before it was changed, " +
                      "or a call of another tool. Pass the values the call that handed it on did, or leave the cursor out to start this search from its top."
                    : $"'cursor' was handed on by another search: a call of {tool.Name} before it was changed, or a call of another tool. " +
                      "Leave the cursor out to start this search from its top.")
            : null;

    /// <summary>
    /// The window a search reads. A call that goes on from a cursor reads the window the cursor was
    /// handed on in: an end the call does not name is the cursor window's — the default window is
    /// not taken —, and the times it names are resolved against the instant the search's first call
    /// was made, which the cursor carries; not against this call's own, which would move the window
    /// from under the cursor between two calls: newest first, the events of the part that fell off
    /// its bottom would never be read, and oldest first, those between the cursor and a bottom that
    /// rose past it. A cursor of the releases before this one carries no window: the call resolves
    /// its own, as they did. Either way the window is held to the profile's widest. A cursor that
    /// does not parse is resolved as none here, and refused where it was before.
    /// </summary>
    private static bool TryWindow(ToolCall call, Resume resume, TimeSpan defaultSpan, out DateTimeOffset from, out DateTimeOffset to,
        out SearchCursor.Frame frame, out string? windowNote, out string? error)
    {
        var carried = resume.Frame;
        var anchor  = carried is { } c ? new DateTimeOffset(c.AnchorTicks, TimeSpan.Zero) : call.Now;
        bool ok = TimeWindow.TryResolve(call.Str("from"), call.Str("to"), anchor, call.MaxWindow, defaultSpan,
            carried is { } f ? new DateTimeOffset(f.FromTicks, TimeSpan.Zero) : null,
            carried is { } t ? new DateTimeOffset(t.ToTicks, TimeSpan.Zero) : null,
            out from, out to, out windowNote, out error);
        frame = new SearchCursor.Frame(anchor.UtcTicks, from.UtcTicks, to.UtcTicks);
        return ok;
    }

    private async Task<ToolResult> SearchAsync(ToolCall call, CancellationToken ct)
    {
        var resume = ReadCursor(call);
        if (!TryWindow(call, resume, TimeWindow.Default, out var from, out var to, out var frame, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        var prepared = FilterGuard.Prepare(call.Str("filter"), call.Policy, store.Vault, call.Profile.Services);
        if (prepared.Error is not null) return ToolResult.Refused(prepared.Kind, prepared.Error, call.Str("filter"));

        string? service = call.Str("service");
        if (service is not null && !FilterGuard.MaySee(call.Profile, service))
            return ToolResult.Refused(RefusalKind.Scope, $"This profile does not see the service '{service}'.");

        HashSet<LogLevel>? levels = null;
        if (call.Strings("levels") is { } names)
        {
            levels = [];
            foreach (string name in names)
            {
                if (!LogLevelExtensions.TryParse(name, out var level))
                    return ToolResult.Refused(RefusalKind.Input, $"'{name}' is not a level. Levels: Verbose, Debug, Information, Warning, Error, Fatal.");
                levels.Add(level);
            }
            if (levels.Count == 6) levels = null;
        }

        if (resume.Bad) return BadCursor();
        bool oldestFirst = string.Equals(call.Str("order"), "oldest", StringComparison.OrdinalIgnoreCase);
        string print = SearchCursor.Print(call.Str("filter"), service, levels, oldestFirst);
        if (OtherSearch(resume, print) is { } other) return other;

        return await RunSearchAsync(new SearchSpec
        {
            Filter      = FilterGuard.Compose(prepared.Node, call.Profile, service),
            AsWritten   = call.Str("filter"),
            Levels      = levels,
            Fields      = call.Strings("fields") is { } f ? new HashSet<string>(f, StringComparer.OrdinalIgnoreCase) : null,
            Limit       = Math.Clamp(call.Int("limit") ?? 50, 1, call.MaxEvents),
            OldestFirst = oldestFirst,
            AfterTicks  = resume.AfterTicks,
            AfterId     = resume.AfterId,
            From        = from,
            To          = to,
            WindowNote  = windowNote,
            Frame       = frame,
            Handed      = resume.Frame,
            Print       = print,
        }, call, ct);
    }

    /// <summary>
    /// A published tool: its filter with the call's arguments bound in as literals, then the
    /// same road as <c>logs_search</c> — the same guard on hidden fields, the same scope, the
    /// same masking, the same answer.
    /// </summary>
    public async Task<ToolResult> RunPublishedAsync(McpPublishedTool tool, ToolCall call, CancellationToken ct)
    {
        var resume = ReadCursor(call);
        if (!TryWindow(call, resume, TimeSpan.FromMinutes(tool.DefaultWindowMinutes),
                out var from, out var to, out var frame, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        var (bound, reference, bindError) = PublishedToolBinder.Bind(tool, call.Args);
        if (bindError is not null) return ToolResult.Refused(RefusalKind.Input, bindError);

        var prepared = FilterGuard.Prepare(bound, call.Policy, store.Vault, call.Profile.Services);
        if (prepared.Error is not null) return ToolResult.Refused(prepared.Kind, prepared.Error, bound);

        // An argument is a value, bound in as a quoted literal — and this is where that is
        // checked rather than trusted: the filter with the arguments in it has to be the filter
        // the tool's author wrote, shape for shape. If quoting ever let a value through as more
        // than a value, the two would differ, and the call would stop here.
        var written = FilterGuard.Prepare(reference, call.Policy, store.Vault, call.Profile.Services);
        if (written.Error is not null || !string.Equals(FilterGuard.Shape(written.Node), FilterGuard.Shape(prepared.Node), StringComparison.Ordinal))
            return ToolResult.Refused(RefusalKind.Input,
                $"These arguments would change the filter of {tool.Name} itself, not only the values in it. The call was not run.", bound);

        if (resume.Bad) return BadCursor();
        // The filter with the call's values in it: a call with other values searches for other events.
        string print = SearchCursor.Print(bound, null, null, tool.OldestFirst);
        if (OtherSearch(resume, print, tool) is { } other) return other;

        return await RunSearchAsync(new SearchSpec
        {
            Filter      = FilterGuard.Compose(prepared.Node, call.Profile),
            AsWritten   = bound,
            Fields      = tool.Fields.Count == 0 ? null : new HashSet<string>(tool.Fields, StringComparer.OrdinalIgnoreCase),
            Limit       = Math.Clamp(tool.MaxEvents, 1, call.MaxEvents),
            OldestFirst = tool.OldestFirst,
            AfterTicks  = resume.AfterTicks,
            AfterId     = resume.AfterId,
            From        = from,
            To          = to,
            WindowNote  = windowNote,
            Frame       = frame,
            Handed      = resume.Frame,
            Print       = print,
        }, call, ct);
    }

    /// <summary>
    /// The note of a call that goes on from a cursor over another window than the one the cursor
    /// was handed on in (<paramref name="handed"/>). The calls before it read that window from its
    /// end down to the cursor (newest first) or from its start up to it (oldest first); this call
    /// reads this window from the cursor on. So nothing of this window is left out while the part
    /// the calls before read lies within theirs; a part past their window's end (newest first), or
    /// before its start (oldest first), no call read, and the note names it.
    ///
    /// <para>Both windows, and the edge of that part, are written to the millisecond: a window copied
    /// from the header, which says whole seconds, differs from the cursor's by a part of a second,
    /// and the note has to show by how much. The edge is rounded away from the part the calls before
    /// read — the end down, the start up —, so that the part named holds all of what no call read.</para>
    /// </summary>
    private static void NoteOtherWindow(StringBuilder sb, SearchCursor.Frame handed, SearchCursor.Frame frame, bool oldestFirst)
    {
        static string At(long ticks) => new DateTime(ticks, DateTimeKind.Utc).ToString(Instant, CultureInfo.InvariantCulture);
        sb.Append("note: this window, ").Append(At(frame.FromTicks)).Append(" … ").Append(At(frame.ToTicks))
          .Append(" UTC, is not the one the cursor was handed on in, ")
          .Append(At(handed.FromTicks)).Append(" … ").Append(At(handed.ToTicks)).Append(" UTC");
        if (oldestFirst ? frame.FromTicks >= handed.FromTicks : frame.ToTicks <= handed.ToTicks)
        {
            sb.Append("; the search goes on from the cursor in this one.\n");
            return;
        }
        // Written, an instant loses what is under its millisecond: an end is rounded down by that
        // alone; a start is rounded up here — no further than the last instant a timestamp holds.
        const long Ms = TimeSpan.TicksPerMillisecond;
        long edge = oldestFirst ? Math.Min((handed.FromTicks + Ms - 1) / Ms * Ms, DateTime.MaxValue.Ticks) : handed.ToTicks;
        sb.Append(": the search goes on from the cursor in this one, and its events ")
          .Append(oldestFirst ? "before " : "after ").Append(At(edge))
          .Append(" UTC, which no call before read, are not in these results. Pass from and to as the call that handed it on did, ")
          .Append("to go on in that window, or leave the cursor out to search this one afresh.\n");
    }

    private async Task<ToolResult> RunSearchAsync(SearchSpec spec, ToolCall call, CancellationToken ct)
    {
        var policy = call.Policy;
        var page = await FetchAsync(spec.Filter, spec.From, spec.To, spec.Levels,
                                    spec.OldestFirst ? QueryDirection.Forward : QueryDirection.Backward,
                                    spec.AfterTicks, spec.AfterId, call.Profile, spec.Limit, ct);

        // Events go into the answer in the order the query returned them, until the budget is
        // spent. Each is masked as it is taken, so nothing is counted that was not sent.
        var stats   = new MaskStats();
        var shown   = new List<MaskedEvent>(page.Events.Count);
        var seen    = new HashSet<string>(StringComparer.Ordinal);
        int used    = EventTable.HeaderCost;
        bool trimmed = false;
        foreach (var ev in page.Events)
        {
            var own    = new MaskStats(stats);
            var masked = policy.Mask(ev, own, spec.Fields);
            bool known = seen.Contains(masked.Template);
            int cost   = EventTable.CostOf(masked, seen);
            if (shown.Count > 0 && used + cost > call.BudgetChars)
            {
                if (!known) seen.Remove(masked.Template);
                trimmed = true;
                break;
            }
            used += cost;
            shown.Add(masked);
            stats.Merge(own);
        }

        bool timedOut = call.TimedOut();
        var sb = new StringBuilder(used + 256);
        sb.Append(shown.Count).Append(shown.Count == 1 ? " event" : " events");
        if (shown.Count > 0) sb.Append(" · ").Append(seen.Count).Append(seen.Count == 1 ? " template" : " templates");
        sb.Append(" · ").Append(spec.From.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture))
          .Append(" … ").Append(spec.To.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC")
          .Append(spec.OldestFirst ? " · oldest first\n" : " · newest first\n");
        if (spec.WindowNote is not null) sb.Append("note: ").Append(spec.WindowNote).Append('\n');
        if (spec.Handed is { } handed && (handed.FromTicks != spec.Frame.FromTicks || handed.ToTicks != spec.Frame.ToTicks))
            NoteOtherWindow(sb, handed, spec.Frame, spec.OldestFirst);
        if (timedOut) sb.Append("note: the search ran out of its time budget, so this is a part of the result. Narrow the window or the filter.\n");
        else if (page.PartialReason is { } reason) sb.Append("note: PARTIAL — ").Append(reason).Append(". Events may be missing.\n");

        EventTable.Write(sb, shown);

        // Where to go on from: the last event shown, or — when a whole page of events was read
        // and none of them was this profile's to see — the last one read.
        (long Ticks, ulong Id)? resume = trimmed || (page.More && shown.Count > 0)
            ? (shown[^1].Source.Timestamp.UtcTicks, shown[^1].Source.Id.RawValue)
            : page.More ? page.Resume : null;

        sb.Append('\n');
        if (resume is { } next)
            sb.Append(trimmed ? "more: the answer reached its size budget. " : "more: ")
              .Append("call again with the same arguments and cursor=").Append(SearchCursor.Format(next.Ticks, next.Id, spec.Frame, spec.Print)).Append('\n');
        else if (shown.Count == 0 && spec.AfterTicks is null)
            sb.Append(page.PartialReason is null ? "No events match in this window.\n" : "No events match in the part of the window that was read.\n");
        else
            // After a cursor, an answer with nothing left to send is the end of what the answers
            // before it sent, which were events of this window: never "no events match".
            sb.Append("end of results\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = timedOut ? ToolResult.TimedOut : trimmed || page.PartialReason is not null ? ToolResult.Trimmed : ToolResult.Ok,
            Events = shown.Count,
            Stats  = stats,
            Filter = spec.AsWritten,
        };
    }

    // ── logs_aggregate ────────────────────────────────────────────────────────

    private async Task<ToolResult> AggregateAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        var policy = call.Policy;
        string? asWritten = call.Str("query");
        var leftOut  = new MaskStats();
        var prepared = FilterGuard.PrepareAggregation(asWritten, policy, store.Vault, call.Profile, leftOut);
        if (prepared.Query is not { } query) return ToolResult.Refused(prepared.Kind, prepared.Error!, asWritten);

        var result = await RunAggregationAsync(query, from, to, ct);

        var stats  = new MaskStats();
        var header = new List<string>(result.KeyColumns.Count + result.ValueColumns.Count);
        header.AddRange(result.KeyColumns);
        header.AddRange(result.ValueColumns);

        var rows = new List<string?[]>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            var cells = new string?[header.Count];
            // The events of a group are all of services the rules treat alike, and its key is shown as they show it.
            IReadOnlyList<string> services = query.Apart is null ? call.Profile.Services : [policy.KindOf(row.Service)];
            for (int k = 0; k < row.Key.Length; k++)
                cells[k] = GroupKey(query.Keys[k].Property, row.Key[k], policy, stats, services) is { } key ? EventTable.Cell(key) : null;
            for (int v = 0; v < row.Values.Length; v++)
                cells[row.Key.Length + v] = Cell(query.Aggregates[v], row.Values[v], policy, stats, call.Profile.Services);
            rows.Add(cells);
        }

        var sb = new StringBuilder();
        sb.Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC · ")
          .Append(result.Scanned).Append(" events read · ").Append(result.GroupsFound).Append(result.GroupsFound == 1 ? " group\n" : " groups\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (result.Partial)
            sb.Append("note: PARTIAL — ").Append(result.PartialReason ?? "the scan stopped early").Append(". The numbers are floors, not totals.\n");
        if (result.GroupsFound > result.Rows.Count)
            sb.Append("note: ").Append(result.Rows.Count).Append(" of ").Append(result.GroupsFound).Append(" groups shown, largest first.\n");
        AppendLeftOut(sb, leftOut);
        stats.Merge(leftOut);
        sb.Append('\n');
        EventTable.WriteGrid(sb, header, rows);

        return new ToolResult
        {
            Text   = sb.ToString(),
            // A table whose scan stopped early is a part of the answer, and is recorded as one:
            // as out of time when that is what stopped it, as cut short otherwise.
            Status = call.TimedOut() ? ToolResult.TimedOut : result.Partial ? ToolResult.Trimmed : ToolResult.Ok,
            Stats  = stats,
            Filter = asWritten,
        };
    }

    /// <summary>
    /// The values no sum, minimum, maximum, average or percentile of a table is made of (<see cref="MaskingPolicy.AdmitsToAggregate"/>):
    /// one that silently lacks some of its values is a wrong one that looks right.
    /// </summary>
    internal static void AppendLeftOut(StringBuilder sb, MaskStats leftOut)
    {
        if (leftOut.Total > 0)
            sb.Append("note: ").Append(leftOut.Total).Append(leftOut.Total == 1 ? " value was" : " values were")
              .Append(" left out of sum, min, max, avg and percentiles: by their digits they are card numbers or IINs, which an answer does not carry. count() counts them.\n");
        if (leftOut.NumbersInText > 0)
            sb.Append("note: ").Append(leftOut.NumbersInText).Append(leftOut.NumbersInText == 1 ? " value was" : " values were")
              .Append(" left out of sum, min, max, avg and percentiles: numbers stored as text, more often identifiers than measurements. count() counts them, " +
                      "and an administrator lets them in with a 'keep' rule on the field.\n");
    }

    /// <summary>
    /// One number of a table. A count is a count; any other aggregate is made of the values
    /// themselves — a maximum is one of them — so it goes past the detectors like a value does.
    /// A table is made of the events the calling profile reads, and its cells are judged by the
    /// rules of those services (<paramref name="services"/>), as its where-clause is.
    /// </summary>
    private static string? Cell(
        AggregateSpec aggregate, double? value, MaskingPolicy policy, MaskStats stats, IReadOnlyList<string> services) =>
        value is not { } number ? null
        : aggregate.Kind == AggregateKind.Count || aggregate.Property is null ? Number(number)
        : policy.MaskNumber(FilterGuard.RulePath(aggregate.Property), number, stats, services);

    /// <summary>Runs an aggregation whose where-clause already carries the profile's scope (see <see cref="FilterGuard"/>).</summary>
    private async Task<AggregationResult> RunAggregationAsync(
        AggregationQuery query, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        await new AggregationExecutor(executor, headerScan: storage).ExecuteAsync(query, from, to, ct);

    /// <summary>
    /// A group key as a cell. A built-in field — one the ENGINE reads as built-in, by its own
    /// table — is never a hidden one; but some of them are text a service wrote
    /// (<see cref="FilterGuard.IsWrittenText"/>) and go past the detectors as they do in a search.
    /// Everything else is a property, whatever its name begins with, and the rules judge it.
    /// </summary>
    internal static string? GroupKey(string encoded, string? value, MaskingPolicy policy, MaskStats stats, IReadOnlyList<string> services)
    {
        if (value is null) return null;
        if (!BuiltinFields.TryResolve(encoded, out var field))
            return policy.MaskGroupKey(FilterGuard.RulePath(encoded), value, stats, services);
        return FilterGuard.IsWrittenText(field) ? policy.MaskText(value, stats) : value;
    }

    private static string? Number(double? value) => value is not { } v ? null
        : v == Math.Floor(v) && Math.Abs(v) < 1e15 ? ((long)v).ToString(CultureInfo.InvariantCulture)
        : v.ToString("0.###", CultureInfo.InvariantCulture);

    // ── logs_overview ─────────────────────────────────────────────────────────

    private async Task<ToolResult> OverviewAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        string? service = call.Str("service");
        if (service is not null && !FilterGuard.MaySee(call.Profile, service))
            return ToolResult.Refused(RefusalKind.Scope, $"This profile does not see the service '{service}'.");

        var policy     = call.Policy;
        var stats      = new MaskStats();
        var notes      = new List<string>();
        if (windowNote is not null) notes.Add(windowNote);

        // The columns are fixed text. The where-clause is a tree, written out with the profile's
        // scope like every other filter here — a service's name is never pasted into a query.
        async Task<AggregationResult?> Ask(string columns, FilterNode? where = null)
        {
            if (ct.IsCancellationRequested) return null;
            try
            {
                var shape  = AggregationParser.Parse(columns);
                var result = await RunAggregationAsync(new AggregationQuery
                {
                    Aggregates = shape.Aggregates,
                    Keys       = shape.Keys,
                    FilterText = FilterGuard.Compose(where, call.Profile, service),
                    Limit      = shape.Limit,
                    TiesByKey  = shape.Keys.All(static key => FilterGuard.IsShownAsStored(key.Property)),
                }, from, to, ct);
                if (result.Partial && notes.TrueForAll(static n => !n.StartsWith("PARTIAL", StringComparison.Ordinal)))
                    notes.Add($"PARTIAL — {result.PartialReason ?? "a scan stopped early"}. The numbers are floors, not totals.");
                return result;
            }
            catch (OperationCanceledException) { return null; }
        }

        var byServiceLevel = await Ask("select count(*) group by @service, @l limit 200");
        var templates      = await Ask("select count(*) group by @mt, @l limit 12");
        var exceptions     = await Ask("select count(*) group by @x.type limit 10", FilterGuard.HasException());

        var sb = new StringBuilder();
        long total = 0;
        var levels   = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var services = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (byServiceLevel is not null)
            foreach (var row in byServiceLevel.Rows)
            {
                long count = (long)(row.Values[0] ?? 0);
                total += count;
                string svc = row.Key[0] ?? "(no service)", level = row.Key[1] ?? "Information";
                services[svc] = services.GetValueOrDefault(svc) + count;
                levels[level] = levels.GetValueOrDefault(level) + count;
            }

        sb.Append("logs ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC (")
          .Append(TimeWindow.Describe(to - from)).Append(") · ").Append(total).Append(" events");
        if (service is not null) sb.Append(" · ").Append(service);
        sb.Append('\n');
        foreach (string note in notes) sb.Append("note: ").Append(note).Append('\n');
        if (call.TimedOut()) sb.Append("note: the overview ran out of its time budget; what is missing below was not counted. Narrow the window.\n");

        if (total > 0)
        {
            sb.Append("levels    ");
            bool first = true;
            foreach (string level in (ReadOnlySpan<string>)["Fatal", "Error", "Warning", "Information", "Debug", "Verbose"])
            {
                if (!levels.TryGetValue(level, out long n) || n == 0) continue;
                if (!first) sb.Append(" · ");
                sb.Append(level).Append(' ').Append(n);
                first = false;
            }
            sb.Append("\nservices  ");
            var ordered = services.OrderByDescending(static s => s.Value).ToList();
            for (int i = 0; i < ordered.Count && i < 12; i++)
            {
                if (i > 0) sb.Append(" · ");
                sb.Append(ordered[i].Key).Append(' ').Append(ordered[i].Value);
            }
            if (ordered.Count > 12) sb.Append(" · +").Append(ordered.Count - 12).Append(" more");
            sb.Append('\n');
        }

        if (templates is { Rows.Count: > 0 })
        {
            var rows = new List<string?[]>(templates.Rows.Count);
            foreach (var row in templates.Rows)
                rows.Add([Number(row.Values[0]), row.Key[1], row.Key[0] is { } t ? Truncate(policy.MaskText(t, stats), 200) : null]);
            sb.Append("\nmost frequent message templates\n");
            EventTable.WriteGrid(sb, ["count", "level", "template"], rows);
        }

        if (exceptions is { Rows.Count: > 0 })
        {
            var rows = new List<string?[]>(exceptions.Rows.Count);
            foreach (var row in exceptions.Rows) rows.Add([Number(row.Values[0]), row.Key[0]]);
            sb.Append("\nexception types\n");
            EventTable.WriteGrid(sb, ["count", "type"], rows);
        }

        if (total == 0 && byServiceLevel is not null) sb.Append("No events in this window.\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : ToolResult.Ok,
            Stats  = stats,
        };
    }

    // ── logs_context ──────────────────────────────────────────────────────────

    private async Task<ToolResult> ContextAsync(ToolCall call, CancellationToken ct)
    {
        if (call.Str("ref") is not { } raw || !EventRef.TryParse(raw, out ulong id, out long msTicks))
            return ToolResult.Refused(RefusalKind.Input, "'ref' is not an event reference. Pass the ref of a logs_search row exactly as the row gave it.");

        var profile = call.Profile;
        var policy  = call.Policy;

        // The reference names the millisecond the event's own timestamp falls in, so the event
        // is found by reading that one millisecond — no scan, whatever the size of the store.
        var at = new DateTimeOffset(msTicks, TimeSpan.Zero);
        LogEvent? target = null;
        await foreach (var ev in executor.ExecuteAsync(new QueryRequest
        {
            FromUtc   = at,
            ToUtc     = at.AddTicks(TimeSpan.TicksPerMillisecond - 1),
            Count     = 10_000,
            Direction = QueryDirection.Forward,
        }, ct).ConfigureAwait(false))
        {
            if (ev.Id.RawValue != id) continue;
            target = ev;
            break;
        }
        if (target is null || !FilterGuard.InScope(profile, target))
            return ToolResult.Refused(RefusalKind.Scope, "There is no event with this ref among the events this profile sees. A ref comes from a logs_search row; the event may also have passed its retention.");

        var stats = new MaskStats();
        var sb    = new StringBuilder(2_048);
        EventTable.WriteDetail(sb, policy.Mask(target, stats), maxStackChars: Math.Max(2_000, call.BudgetChars / 3), maxChars: call.BudgetChars);
        int events = 1;

        int before = Math.Clamp(call.Int("before") ?? 5, 0, 50);
        int after  = Math.Clamp(call.Int("after")  ?? 5, 0, 50);
        long ticks = target.Timestamp.UtcTicks;
        if (before + after > 0)
        {
            string sameService = FilterGuard.Compose(null, profile, target.ServiceName);
            var hour  = TimeSpan.FromHours(1);
            var older = before == 0 ? null : await FetchAsync(sameService, target.Timestamp - hour, target.Timestamp, null,
                QueryDirection.Backward, ticks, target.Id, profile, before, ct);
            var newer = after == 0 ? null : await FetchAsync(sameService, target.Timestamp, target.Timestamp + hour, null,
                QueryDirection.Forward, ticks, target.Id, profile, after, ct);

            var timeline = new List<MaskedEvent>(before + after + 1);
            if (older is not null)
                for (int i = older.Events.Count - 1; i >= 0; i--) timeline.Add(policy.Mask(older.Events[i], stats));
            timeline.Add(policy.Mask(target, new MaskStats(stats)));   // counted once, above
            if (newer is not null)
                foreach (var ev in newer.Events) timeline.Add(policy.Mask(ev, stats));

            sb.Append("\nbefore and after in ").Append(target.ServiceName ?? "the events this profile sees")
              .Append(" (oldest first; > marks this event)\n");
            EventTable.WriteTimeline(sb, timeline, id, withService: target.ServiceName is null, maxChars: call.BudgetChars - sb.Length);
            events = timeline.Count;
        }

        if ((call.Bool("trace") ?? true) && TraceIdHelper.FormatTraceId(target.TraceIdHi, target.TraceIdLo) is { } traceId)
        {
            var half  = TimeSpan.FromMinutes(30);
            var trace = await FetchAsync(FilterGuard.Compose(FilterGuard.InTrace(traceId), profile),
                target.Timestamp - half, target.Timestamp + half, null, QueryDirection.Forward, null, null, profile, 60, ct);
            if (trace.Events.Count > 1)
            {
                var masked = trace.Events.ConvertAll(ev => policy.Mask(ev, ev.Id.RawValue == id ? new MaskStats(stats) : stats));
                sb.Append("\nsame trace ").Append(traceId).Append(" (oldest first)\n");
                EventTable.WriteTimeline(sb, masked, id, withService: true, maxChars: call.BudgetChars - sb.Length);
                if (trace.More) sb.Append("… the trace has more events\n");
                events += masked.Count - 1;
            }
        }

        if (call.TimedOut()) sb.Append("\nnote: the call ran out of its time budget; the surroundings above may be incomplete.\n");
        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : ToolResult.Ok,
            Events = events,
            Stats  = stats,
        };
    }

    // ── logs_fields ───────────────────────────────────────────────────────────

    private sealed class FieldInfo
    {
        /// <summary>The name the property is stored under: what the rules judge it by.</summary>
        public required string Stored { get; init; }
        public int Count;
        public readonly SortedSet<string> Types = new(StringComparer.Ordinal);
        public readonly List<string> Examples = new(3);
    }

    private async Task<ToolResult> FieldsAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        string? service = call.Str("service");
        if (service is not null && !FilterGuard.MaySee(call.Profile, service))
            return ToolResult.Refused(RefusalKind.Scope, $"This profile does not see the service '{service}'.");

        var policy = call.Policy;
        var page = await FetchAsync(FilterGuard.Compose(null, call.Profile, service),
            from, to, null, QueryDirection.Backward, null, null, call.Profile, want: 1_000, ct);

        var stats    = new MaskStats();
        var fields   = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        var services = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in page.Events)
        {
            string svc = ev.ServiceName ?? "(no service)";
            services[svc] = services.GetValueOrDefault(svc) + 1;

            // The properties alone: this answer shows no template and no exception, so neither
            // is read, and nothing in them is counted as hidden.
            var (masked, storedNames) = policy.MaskProperties(ev, new MaskStats(stats));
            var raw = ev.Properties;
            HashSet<string>? shown = null;
            for (int i = 0; i < masked.Count; i++)
            {
                var (key, cell) = masked[i];
                string stored   = storedNames[i];
                if (!fields.TryGetValue(key, out var info)) fields[key] = info = new FieldInfo { Stored = stored };
                info.Count++;
                info.Types.Add(TypeName(raw is not null && raw.TryGetValue(stored, out object? value) ? value : null));
                if (info.Examples.Count >= 3) continue;
                string example = Truncate(EventTable.Cell(cell), 36);
                if (info.Examples.Contains(example)) continue;
                info.Examples.Add(example);
                (shown ??= new HashSet<string>(StringComparer.Ordinal)).Add(stored);
            }
            // What is counted as hidden is what this answer shows: the properties an example was
            // taken from, and no others of the same event.
            if (shown is not null) policy.MaskProperties(ev, stats, shown);
        }

        var sb = new StringBuilder();
        sb.Append("properties in ").Append(page.Events.Count).Append(page.More ? " most recent events" : " events");
        if (service is not null) sb.Append(" of ").Append(service);
        sb.Append(" · ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');

        if (fields.Count == 0)
            sb.Append("No properties: there are no events in this window.\n");
        else
        {
            var ordered = fields.OrderByDescending(static f => f.Value.Count).ThenBy(static f => f.Key, StringComparer.Ordinal).ToList();
            var rows = new List<string?[]>(Math.Min(ordered.Count, 60));
            foreach (var (name, info) in ordered.Take(60))
                rows.Add([
                    name,
                    info.Count.ToString(CultureInfo.InvariantCulture),
                    string.Join('|', info.Types),
                    // "= only": tested for equality only, and a token may be compared with it. A
                    // field that only some of the services this profile reads hide is tested the
                    // same way, but a token compared with it would find its value in the open in
                    // the others. A field hidden only in services the profile does not read is,
                    // to this profile, not a hidden one.
                    !policy.HidesField(info.Stored, call.Profile.Services) ? ""
                        : policy.HidesEverywhere(info.Stored, call.Profile.Services) ? "= only" : "= only, no token",
                    string.Join(", ", info.Examples),
                ]);
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["property", "events", "type", "filter", "examples"], rows);
            if (ordered.Count > 60) sb.Append("… ").Append(ordered.Count - 60).Append(" rarer properties not listed\n");

            sb.Append("\nservices in these events: ");
            sb.AppendJoin(" · ", services.OrderByDescending(static s => s.Value).Select(static s => $"{s.Key} {s.Value}"));
            sb.Append('\n');
        }

        sb.Append('\n').Append(BuiltInTools.FilterReference);
        if (sb[^1] != '\n') sb.Append('\n');

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : ToolResult.Ok,
            Stats  = stats,
        };
    }

    private static string TypeName(object? value) => value switch
    {
        null   => "null",
        string => "string",
        bool   => "bool",
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => "number",
        System.Collections.IDictionary => "object",
        System.Collections.IEnumerable => "array",
        _ => "value",
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");

    // ── Reading events ────────────────────────────────────────────────────────

    /// <summary>
    /// A page of events: the ones found, whether there are more, and — when a whole page was
    /// read without filling the request — the last event read, to go on from. With a reason where
    /// the filter's pattern ran out of time on some values, and events may be missing from it.
    /// </summary>
    private sealed record Page(List<LogEvent> Events, bool More, (long Ticks, ulong Id)? Resume, string? PartialReason);

    /// <summary>
    /// Reads up to <paramref name="want"/> events the profile may see. The filter already carries
    /// the profile's scope (<see cref="FilterGuard.Compose"/>); each event is checked against it
    /// once more here, and an event that check stops is neither returned nor a place to resume
    /// from — a cursor is a time and an id, and must not be those of an event of another service.
    /// </summary>
    private async Task<Page> FetchAsync(
        string? filter, DateTimeOffset from, DateTimeOffset to, HashSet<LogLevel>? levels, QueryDirection direction,
        long? afterTicks, EventId? afterId, McpProfile profile, int want, CancellationToken ct)
    {
        int ask = (int)Math.Min(10_000, (long)want * 2 + 64);
        var compiled = CompiledFilter.Compile(filter);
        var request  = new QueryRequest
        {
            Filter              = filter,
            Prepared            = compiled,
            FromUtc             = from,
            ToUtc               = to,
            Count               = ask,
            Direction           = direction,
            AfterTimestampTicks = afterTicks,
            AfterEventId        = afterId,
            Levels              = levels,
        };

        var events = new List<LogEvent>(Math.Min(want, 256));
        int read = 0;
        bool more = false;
        LogEvent? last = null;
        try
        {
            await foreach (var ev in executor.ExecuteAsync(request, ct).ConfigureAwait(false))
            {
                if (events.Count == want) { more = true; break; }   // one past what was wanted
                read++;
                if (!FilterGuard.InScope(profile, ev)) continue;
                last = ev;
                events.Add(ev);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The budget: what was found before it ran out is the answer, and is said to be a part.
        }

        (long, ulong)? resume = null;
        if (!more && read >= ask && last is not null)
        {
            more   = true;
            resume = (last.Timestamp.UtcTicks, last.Id.RawValue);
        }
        return new Page(events, more, resume, compiled.PartialReason);
    }
}
