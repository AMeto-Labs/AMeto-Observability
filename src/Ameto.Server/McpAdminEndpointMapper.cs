using System.Buffers;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Storage;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;

namespace Ameto.Server;

/// <summary>
/// The AI endpoint's search slots are the server's own: an AI call waits in the same queue, for
/// the same slots, under the same time budget as a search from the Logs page.
/// </summary>
internal sealed class QueryGuardSearchGate(QueryGuard guard) : ISearchGate
{
    public TimeSpan Budget => guard.Timeout;

    public async ValueTask<IDisposable?> TryEnterAsync(CancellationToken ct)
    {
        QueryGuard.Lease? lease;
        QueryGuard.Claim? claim = null;
        try { lease = await guard.TryEnterAsync(ct, out claim); }
        catch
        {
            claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
            throw;
        }
        return lease is { } taken ? new Slot(taken) : null;
    }

    private sealed class Slot(QueryGuard.Lease lease) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) lease.Dispose();
        }
    }
}

/// <summary>
/// The settings API behind Settings → AI / MCP: the section's switch and limits, AI profiles and
/// their keys, the masking rules with a preview of what they do to an event, and the record of
/// the AI's calls. All of it is an admin's: each change widens or narrows what leaves the server, and
/// what is read here says how it is kept in.
/// </summary>
internal static class McpAdminEndpointMapper
{
    /// <summary>The detectors as Settings lists them; the id is the one a call's masking breakdown counts under.</summary>
    private static readonly (MaskDetectors Flag, string Id, string Name)[] Detectors =
    [
        Detector(MaskDetectors.CardNumber, "Card number"),
        Detector(MaskDetectors.Email,      "Email address"),
        Detector(MaskDetectors.Phone,      "Phone number"),
        Detector(MaskDetectors.Iin,        "IIN / BIN"),
        Detector(MaskDetectors.Secret,     "Bearer and JWT tokens"),
        Detector(MaskDetectors.Iban,       "IBAN"),
    ];

    private static (MaskDetectors Flag, string Id, string Name) Detector(MaskDetectors flag, string name) =>
        (flag, SensitiveValueDetectors.IdOf(flag), name);

    /// <summary>The most calls one summary reads; past it the figures are of the newest calls only.</summary>
    private const int SummaryCeiling = 50_000;

    /// <summary>The events one page of the log preview reads: enough that the AI's own records rarely take two.</summary>
    private const int PreviewPage = 100;

    /// <summary>
    /// The built-in tools of the builds that recorded no tool id with a call: the log tools. Only
    /// these can own such a record by its name; a built-in tool added since cannot.
    /// </summary>
    private static readonly string[] EarlierBuiltInTools =
        [BuiltInTools.Overview, BuiltInTools.Search, BuiltInTools.Aggregate, BuiltInTools.Context, BuiltInTools.Fields];

    public static void MapMcpAdminEndpoints(this WebApplication app)
    {
        var mcp = app.MapGroup("/api/mcp").RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        // ── The section ───────────────────────────────────────────────────────
        mcp.MapGet("", (McpStore store, McpToolHost host) => Results.Ok(Describe(store, host.Kept)));

        mcp.MapPut("/settings", (McpSettingsRequest body, McpStore store, McpToolHost host) =>
        {
            var current = store.Current.Settings;
            var detectors = current.Detectors;
            if (body.Detectors is { } ids)
            {
                detectors = MaskDetectors.None;
                foreach (string id in ids)
                {
                    int index = Array.FindIndex(Detectors, d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                    if (index < 0) return Results.BadRequest(new { error = $"'{id}' is not a detector.", field = "detectors" });
                    detectors |= Detectors[index].Flag;
                }
            }
            if (body.DisabledTools is { } off)
                foreach (string name in off)
                    if (BuiltInTools.Find(name) is null)
                        return Results.BadRequest(new { error = $"'{name}' is not a built-in tool.", field = "disabledTools" });

            store.UpdateSettings(new McpSettings
            {
                DisabledTools        = body.DisabledTools        ?? current.DisabledTools,
                Enabled              = body.Enabled              ?? current.Enabled,
                Detectors            = detectors,
                ResponseBudgetTokens = body.ResponseBudgetTokens ?? current.ResponseBudgetTokens,
                MaxWindowMinutes     = body.MaxWindowMinutes     ?? current.MaxWindowMinutes,
                MaxEvents            = body.MaxEvents            ?? current.MaxEvents,
                CallsPerMinute       = body.CallsPerMinute       ?? current.CallsPerMinute,
                MaxConcurrent        = body.MaxConcurrent        ?? current.MaxConcurrent,
            });
            return Results.Ok(Describe(store, host.Kept));
        });

        // The last day at a glance, read from the record of calls like everything else here:
        // one pass over the calls of the window, newest first, up to a ceiling. Past the
        // ceiling, or the time budget, the figures are of the newest calls only — and say so.
        mcp.MapGet("/summary", async (
            HttpContext ctx, IQueryExecutor executor, ISearchGate gate, StorageEngine storage, int hours = 24) =>
        {
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
            using var slot = await gate.TryEnterAsync(ctx.RequestAborted);
            if (slot is null) return Busy(ctx);
            using var deadline = Deadline(gate, ctx.RequestAborted);

            hours = Math.Clamp(hours, 1, 31 * 24);
            var summary = new CallSummary();
            bool partial = false;
            try
            {
                await foreach (var ev in executor.ExecuteAsync(new QueryRequest
                {
                    Filter    = "@service = " + FilterGuard.Quote(FilterGuard.AuditService),
                    FromUtc   = DateTimeOffset.UtcNow.AddHours(-hours),
                    Count     = SummaryCeiling + 1,
                    Direction = QueryDirection.Backward,
                }, deadline.Token))
                {
                    if (summary.Calls == SummaryCeiling) { partial = true; break; }
                    summary.Add(ev);
                }
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { partial = true; }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }

            return Results.Ok(summary.ToDto(hours, partial));
        });

        // Every token changes with the secret, so this is its own deliberate call.
        mcp.MapPost("/secret/rotate", (McpStore store) =>
            Results.Ok(new { secretCreatedAt = store.RotateSecret().ToString("O") }));

        // ── Profiles ──────────────────────────────────────────────────────────
        mcp.MapGet("/profiles", (McpStore store) =>
        {
            var snapshot = store.Current;
            return Results.Ok(snapshot.Profiles.Select(p => ProfileDto(p, snapshot)));
        });

        mcp.MapPost("/profiles", (HttpContext ctx, McpProfileRequest body, McpStore store) =>
        {
            if (ToInput(body, store.Current, creating: true, out var input) is { } invalid) return invalid;
            var (profile, key) = store.CreateProfile(input!, ctx.User.FindFirstValue(ClaimTypes.Name) ?? "unknown");
            // The key is in this answer and nowhere else, ever: only its hash is stored.
            return Results.Ok(new { profile = ProfileDto(profile, store.Current), key });
        });

        // A member the body leaves out keeps its value, as for PUT /settings: an update that
        // names only the name must not also open the profile to every service.
        mcp.MapPut("/profiles/{id}", (string id, McpProfileRequest body, McpStore store) =>
        {
            if (ToInput(body, store.Current, creating: false, out var input) is { } invalid) return invalid;
            return store.UpdateProfile(id, input!) is { } profile ? Results.Ok(ProfileDto(profile, store.Current)) : Results.NotFound();
        });

        // What the profile's key is offered — the list tools/list answers it with, built by the
        // same code, so that Settings never shows a list the client does not get.
        mcp.MapGet("/profiles/{id}/tools", (string id, McpStore store, McpToolHost host) =>
        {
            var snapshot = store.Current;
            if (snapshot.FindProfile(id) is not { } profile) return Results.NotFound();
            return Results.Ok(new
            {
                tools = McpToolHost.Offered(profile, snapshot, host.Kept).Select(static t => new
                {
                    name        = t.Name,
                    description = t.Description,
                    // By the definition offered, not by its name: a published tool saved under a
                    // name a built-in tool took later is offered in the built-in one's place.
                    builtIn     = BuiltInTools.Holds(t),
                    inputSchema = t.InputSchema,
                }),
            });
        });

        mcp.MapPost("/profiles/{id}/rotate-key", (string id, McpStore store) =>
            store.RotateKey(id) is { } key ? Results.Ok(new { key }) : Results.NotFound());

        mcp.MapDelete("/profiles/{id}", (string id, McpStore store) =>
            store.DeleteProfile(id) ? Results.NoContent() : Results.NotFound());

        // ── Field rules ───────────────────────────────────────────────────────
        mcp.MapGet("/rules", (McpStore store) => Results.Ok(store.Current.Rules.Select(RuleDto)));

        // A rule given `signals` applies to those, on @name as on any field. A new rule without them
        // gets McpMaskRule.DefaultSignals; a PUT without them keeps the rule's own while its action
        // stays, and gives those of the new kind when it changes — a keep for traces saved again
        // must not become a keep for logs (McpStore.UpsertRule).
        mcp.MapPost("/rules", (McpRuleRequest body, McpStore store) =>
            ToRule(body, out var action, out var signals) is { } invalid
                ? invalid
                : Results.Ok(RuleDto(store.UpsertRule(null, body.Field!, body.Services, action, signals))));

        mcp.MapPut("/rules/{id}", (string id, McpRuleRequest body, McpStore store) =>
        {
            if (!store.Current.Rules.Any(r => r.Id == id)) return Results.NotFound();
            return ToRule(body, out var action, out var signals) is { } invalid
                ? invalid
                : Results.Ok(RuleDto(store.UpsertRule(id, body.Field!, body.Services, action, signals)));
        });

        mcp.MapDelete("/rules/{id}", (string id, McpStore store) =>
            store.DeleteRule(id) ? Results.NoContent() : Results.NotFound());

        // The packs of rules Settings adds with one button, with the fields each would still add.
        mcp.MapGet("/rules/packs", (McpStore store) =>
        {
            var rules = store.Current.Rules;
            return Results.Ok(McpRulePacks.All.Select(p => new
            {
                id          = p.Id,
                name        = p.Name,
                description = p.Description,
                action      = Camel(p.Action.ToString()),
                signals     = McpSignalNames.List(p.Signals),
                fields      = p.Fields,
                // The fields whose rule is not there yet: what adding the pack would add.
                missing     = p.Fields.Where(f => !McpRulePacks.Holds(rules, p, f)),
            }));
        });

        // Adds the pack's missing rules as ordinary rules, and answers with the ones it added.
        mcp.MapPost("/rules/packs/{id}", (string id, McpStore store) =>
            store.AddRulePack(id) is { } added ? Results.Ok(new { added = added.Select(RuleDto) }) : Results.NotFound());

        // ── Published tools ───────────────────────────────────────────────────
        mcp.MapGet("/tools", (McpStore store, McpToolHost host) => Results.Ok(new
        {
            builtIn   = BuiltInTools.All.Select(t => BuiltInDto(t, store.Current.Settings, host.Kept)),
            published = store.Current.Tools.Select(ToolDto),
        }));

        mcp.MapPost("/tools", (HttpContext ctx, McpToolRequest body, McpStore store) =>
        {
            var tool = ToTool(body, existing: null, ctx.User.FindFirstValue(ClaimTypes.Name) ?? "unknown");
            return CheckTool(tool, store) ?? Results.Ok(ToolDto(store.SaveTool(tool)));
        });

        mcp.MapPut("/tools/{id}", (string id, McpToolRequest body, McpStore store) =>
        {
            if (store.Current.Tools.FirstOrDefault(x => x.Id == id) is not { } existing) return Results.NotFound();
            var tool = ToTool(body, existing, existing.CreatedBy);
            return CheckTool(tool, store) ?? Results.Ok(ToolDto(store.SaveTool(tool)));
        });

        mcp.MapDelete("/tools/{id}", (string id, McpStore store) =>
            store.DeleteTool(id) ? Results.NoContent() : Results.NotFound());

        // The editor's test run: a definition as it stands in the form, saved or not, answered
        // exactly as the chosen profile would be answered.
        mcp.MapPost("/tools/test", async (HttpContext ctx, McpToolTestRequest body, McpStore store, McpToolHost host) =>
        {
            var snapshot = store.Current;
            if (!snapshot.SecretReadable) return NoTokens();
            if (body.Tool is null) return Invalid("tool is required.", "tool");
            if (string.IsNullOrEmpty(body.ProfileId) || snapshot.FindProfile(body.ProfileId) is not { } profile)
                return Invalid("Choose the profile to run the tool as.", "profileId");

            var existing = body.Id is null ? null : snapshot.Tools.FirstOrDefault(x => x.Id == body.Id);
            var tool = ToTool(body.Tool, existing, existing?.CreatedBy ?? "");
            if (CheckTool(tool, store) is { } invalid) return invalid;

            var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (body.Arguments is { ValueKind: JsonValueKind.Object } sent)
                foreach (var argument in sent.EnumerateObject()) arguments[argument.Name] = argument.Value.Clone();

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await host.TestAsync(tool, profile, arguments, ctx.RequestAborted);
            return Results.Ok(new
            {
                text        = result.Text,
                isError     = result.IsError,
                status      = result.Status,
                // The template with these arguments in place; null when the arguments did not bind.
                filter      = result.Filter,
                events      = result.Events,
                masked      = result.Stats.Total,
                maskedBy    = MaskedByDto(result.Stats),
                tokens      = result.Text.Length / 3,
                elapsedMs   = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                // What the AI is shown of the tool before it ever calls it.
                definition  = new { name = tool.Name, description = tool.Description, inputSchema = PublishedToolBinder.InputSchema(tool) },
            });
        });

        // How often each tool was called, from the record of calls: by name, as the list of tools
        // has always read it, and by tool — a built-in one by its name, a published one by its id —
        // so that two tools that share a name are counted apart.
        mcp.MapGet("/tools/usage", async (
            HttpContext ctx, McpStore store, IQueryExecutor executor, ISearchGate gate, StorageEngine storage, int days = 7) =>
        {
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
            using var slot = await gate.TryEnterAsync(ctx.RequestAborted);
            if (slot is null) return Busy(ctx);
            using var deadline = Deadline(gate, ctx.RequestAborted);
            try
            {
                var now    = DateTimeOffset.UtcNow;
                var result = await new Ameto.Query.AggregationExecutor(executor, headerScan: storage).ExecuteAsync(
                    AggregationParser.Parse(
                        $"select count(*) where @service = {FilterGuard.Quote(FilterGuard.AuditService)} group by {McpAudit.Fields.Tool}, {McpAudit.Fields.ToolId} limit 500"),
                    now.AddDays(-Math.Clamp(days, 1, 90)), now, deadline.Token);

                var snapshot  = store.Current;
                var byName    = new Dictionary<string, long>(StringComparer.Ordinal);
                var builtIn   = new Dictionary<string, long>(StringComparer.Ordinal);
                var published = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var row in result.Rows)
                {
                    if (row.Key[0] is not { } name) continue;
                    long calls = (long)(row.Values[0] ?? 0);
                    Add(byName, name, calls);
                    switch (row.Key[1])
                    {
                        case McpAudit.BuiltInTool: Add(builtIn, name, calls); break;
                        // A name no tool had: no tool's call, whatever tool has the name since.
                        case McpAudit.NoTool:      break;
                        case { } id:               Add(published, id, calls); break;
                        // Written by an earlier build, which kept no id — this one always writes
                        // one: read by the name, as that build read it. A name was then never both
                        // a built-in and a published tool, so a record by the name of one of ITS
                        // built-in tools is a call to that tool, and any other a call to a
                        // published one — counted for the tool that has the name now, if one does.
                        // A published tool can be renamed (PUT /tools/{id}) or deleted, and a
                        // built-in tool may since have taken the name it had (the traces_* tools):
                        // such a record is in `calls` alone.
                        default:
                            if (EarlierBuiltInTools.Contains(name)) Add(builtIn, name, calls);
                            else if (snapshot.FindTool(name) is { } tool) Add(published, tool.Id, calls);
                            break;
                    }
                }
                return Results.Ok(new { days, partial = result.Partial, calls = byName, builtIn, published });

                static void Add(Dictionary<string, long> counts, string key, long calls) =>
                    counts[key] = counts.GetValueOrDefault(key) + calls;
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(
                    new { error = $"The query exceeded its {gate.Budget.TotalSeconds:0}s budget." },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
        });

        // ── What the AI sees ──────────────────────────────────────────────────
        // One stored event next to the same event as an answer would carry it: it returns the
        // event as stored, so the one who sees it sees what the masking hides.
        mcp.MapPost("/preview", async (
            HttpContext ctx, McpPreviewRequest body, McpStore store, IQueryExecutor executor, ISearchGate gate) =>
        {
            var snapshot = store.Current;
            if (!snapshot.SecretReadable) return NoTokens();
            var signal   = McpSignals.Logs;
            if (body.Signal is not null && (!McpSignalNames.TryParse(body.Signal, out signal) || signal == McpSignals.Metrics))
                return Invalid("signal is logs or traces.", "signal");

            McpProfile? asProfile = null;
            if (!string.IsNullOrEmpty(body.ProfileId))
            {
                if (snapshot.FindProfile(body.ProfileId) is not { } profile) return Results.NotFound();
                asProfile = profile;
            }
            bool strict = string.Equals(body.Mode, "strict", StringComparison.OrdinalIgnoreCase);
            if (signal == McpSignals.Traces) return await PreviewSpanAsync(ctx, body, snapshot, asProfile, strict, gate);

            MaskingPolicy policy = asProfile is not null ? snapshot.PolicyFor(asProfile)
                                 : strict ? snapshot.Strict : snapshot.Standard;

            string? filter = string.IsNullOrWhiteSpace(body.Filter) ? null : body.Filter;
            if (filter is not null)
            {
                try { CompiledFilter.Compile(filter); }
                catch (Exception e) { return Results.BadRequest(new { error = $"Invalid filter: {e.Message}", field = "filter" }); }
            }
            // As a profile, an event its answers could hold: of a service it reads. Read under the
            // scope its tools run under, so that only those services are read; a filter the scope
            // cannot be written into is read as given, and each event judged as it comes.
            if (asProfile is not null)
            {
                try
                {
                    var node = filter is null ? null : FilterParser.Parse(filter);
                    filter = FilterGuard.Compose(node is MatchAllNode ? null : node, asProfile);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            }

            using var slot = await gate.TryEnterAsync(ctx.RequestAborted);
            if (slot is null) return Busy(ctx);
            using var deadline = Deadline(gate, ctx.RequestAborted);

            LogEvent? found = null;
            // A read the budget stopped before its end: then "not found" is not known, and the
            // answer says so — in the same field as a span's.
            bool partial = false;
            try
            {
                // Page by page down the day, each going on below the last event the one before it
                // read, until an event that is not the AI's own audit trail — what nobody wants to
                // preview a rule on — and, as a profile, is of a service it reads; or a page the
                // day ran out in. However many calls the AI made since the event, they cannot hide it.
                var  from       = DateTimeOffset.UtcNow.AddDays(-1);
                long? afterTicks = null;
                Ameto.Core.EventId? afterId = null;
                var  compiled   = CompiledFilter.Compile(filter);
                while (found is null)
                {
                    int read = 0;
                    LogEvent? last = null;
                    await foreach (var ev in executor.ExecuteAsync(new QueryRequest
                    {
                        Filter              = filter,
                        Prepared            = compiled,
                        FromUtc             = from,
                        Count               = PreviewPage,
                        Direction           = QueryDirection.Backward,
                        AfterTimestampTicks = afterTicks,
                        AfterEventId        = afterId,
                    }, deadline.Token))
                    {
                        read++;
                        last = ev;
                        if (string.Equals(ev.ServiceName, FilterGuard.AuditService, StringComparison.OrdinalIgnoreCase)) continue;
                        if (asProfile is not null && !FilterGuard.InScope(asProfile, ev)) continue;
                        found = ev;
                        break;
                    }
                    if (found is not null || read < PreviewPage || last is null) break;
                    afterTicks = last.Timestamp.UtcTicks;
                    afterId    = last.Id;
                }
                // An event the filter's pattern ran out of time on may be the one.
                if (found is null && compiled.PartialReason is not null) partial = true;
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { partial = true; }
            // The log store's executor ends a read whose token is cancelled without a word, so a
            // page the deadline cut reads like the day's last one: the deadline says which it was.
            // An event found before it fell is found, whatever came after.
            if (found is null && deadline.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested) partial = true;

            var buffer = new ArrayBufferWriter<byte>(1024);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteBoolean("found", found is not null);
                w.WriteBoolean("partial", partial);
                if (found is not null)
                {
                    var stats  = new MaskStats();
                    var masked = policy.Mask(found, stats);

                    w.WritePropertyName("stored");
                    LogEventJsonWriter.Write(w, found);

                    w.WriteStartObject("sent");
                    w.WriteString("template", masked.Template);
                    w.WriteStartArray("properties");
                    for (int i = 0; i < masked.Properties.Count; i++)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", masked.Properties[i].Key);
                        w.WriteString("value", masked.Properties[i].Value);
                        // The name it is stored under: the same, unless the name itself held a
                        // value and went out as a token. What "stored" and "sent" are paired by.
                        w.WriteString("stored", masked.StoredNames[i]);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    if (masked.Exception is { } x)
                    {
                        w.WriteStartObject("exception");
                        w.WriteString("type", x.Type);
                        if (x.Message is not null) w.WriteString("message", x.Message);
                        if (x.Stack   is not null) w.WriteString("stack", x.Stack);
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();

                    w.WriteStartObject("masked");
                    w.WriteNumber("total", stats.Total);
                    WriteCounts(w, McpAudit.Fields.Rules,     stats.ByRule);
                    WriteCounts(w, McpAudit.Fields.Strict,    stats.ByStrict);
                    WriteCounts(w, McpAudit.Fields.Detectors, stats.ByDetector);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            return Results.Bytes(buffer.WrittenMemory, "application/json; charset=utf-8");
        });

        // ── Activity ──────────────────────────────────────────────────────────
        // The AI's calls, read back from the log store where McpAudit writes them.
        mcp.MapGet("/activity", async (
            HttpContext ctx, IQueryExecutor executor, ISearchGate gate, StorageEngine storage,
            string? profile = null, string? tool = null, string? status = null,
            string? from = null, string? to = null, int count = 50, string? afterTs = null, string? afterId = null,
            string? signal = null) =>
        {
            if (!TryInstant(from, out var fromUtc) || !TryInstant(to, out var toUtc))
                return Results.BadRequest(new { error = "'from' and 'to' are ISO-8601 timestamps." });
            // The lists of the alerts are recorded under a name of their own, which is no signal a masking rule could be for.
            var onlySignal = string.Equals(signal, McpSignalNames.Alerts, StringComparison.OrdinalIgnoreCase) ? McpSignals.Alerts : McpSignals.None;
            if (!string.IsNullOrEmpty(signal) && onlySignal == McpSignals.None && !McpSignalNames.TryParse(signal, out onlySignal))
                return Results.BadRequest(new { error = "'signal' is logs, traces, metrics or alerts." });

            string filter = "@service = " + FilterGuard.Quote(FilterGuard.AuditService);
            if (!string.IsNullOrEmpty(profile)) filter += $" and {McpAudit.Fields.ProfileId} = {FilterGuard.Quote(profile)}";
            if (!string.IsNullOrEmpty(tool))    filter += $" and {McpAudit.Fields.Tool} = {FilterGuard.Quote(tool)}";
            if (!string.IsNullOrEmpty(status))  filter += $" and {McpAudit.Fields.Status} = {FilterGuard.Quote(status)}";
            // A record written before there were other signals carries none, and was a log call.
            if (onlySignal == McpSignals.Logs)
                filter += $" and ({McpAudit.Fields.Signal} = {FilterGuard.Quote(McpSignalNames.Logs)} or not has({McpAudit.Fields.Signal}))";
            else if (onlySignal != McpSignals.None)
                filter += $" and {McpAudit.Fields.Signal} = {FilterGuard.Quote(McpSignalNames.Of(onlySignal))}";

            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
            using var slot = await gate.TryEnterAsync(ctx.RequestAborted);
            if (slot is null) return Busy(ctx);
            using var deadline = Deadline(gate, ctx.RequestAborted);

            int take = Math.Clamp(count, 1, 500);
            var calls = new List<object>(take);
            bool more = false;
            try
            {
                await foreach (var ev in executor.ExecuteAsync(new QueryRequest
                {
                    Filter              = filter,
                    FromUtc             = fromUtc ?? DateTimeOffset.UtcNow.AddDays(-1),
                    ToUtc               = toUtc,
                    Count               = take + 1,
                    Direction           = QueryDirection.Backward,
                    AfterTimestampTicks = long.TryParse(afterTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks) ? ticks : null,
                    AfterEventId        = ulong.TryParse(afterId, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong raw) ? new Ameto.Core.EventId(raw) : null,
                }, deadline.Token))
                {
                    if (calls.Count == take) { more = true; break; }
                    var p = ev.Properties;
                    calls.Add(new
                    {
                        id        = ev.Id.RawValue.ToString(CultureInfo.InvariantCulture),
                        at        = ev.Timestamp.ToString("O", CultureInfo.InvariantCulture),
                        // Ticks pass 2^53, so the cursor travels as text.
                        afterTs   = ev.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture),
                        tool      = Text(p, McpAudit.Fields.Tool),
                        // Which tool of that name: a published one's id, or a built-in one; no id
                        // and not built in for a name no tool had. Both null on a record an
                        // earlier build wrote, which kept only the name.
                        toolId    = Text(p, McpAudit.Fields.ToolId) is { } id && id != McpAudit.BuiltInTool && id != McpAudit.NoTool ? id : null,
                        builtIn   = Text(p, McpAudit.Fields.ToolId) is { } kept ? kept == McpAudit.BuiltInTool : (bool?)null,
                        signal    = SignalOf(p),
                        profile   = Text(p, McpAudit.Fields.Profile),
                        profileId = Text(p, McpAudit.Fields.ProfileId),
                        status    = Text(p, McpAudit.Fields.Status),
                        events    = Number(p, McpAudit.Fields.Events),
                        masked    = Number(p, McpAudit.Fields.Masked),
                        tokens    = Number(p, McpAudit.Fields.Tokens),
                        elapsedMs = Number(p, McpAudit.Fields.ElapsedMs),
                        arguments = Text(p, McpAudit.Fields.Arguments),
                        refusal   = Text(p, McpAudit.Fields.Refusal),
                        refusalKind = Text(p, McpAudit.Fields.RefusalKind),
                        // For a call refused over the minute's limit: which refusal of that
                        // minute this is. Only the 1st, 2nd, 4th, 8th… are recorded.
                        repeats   = Number(p, McpAudit.Fields.Repeats),
                        filter    = Text(p, McpAudit.Fields.Filter),
                        saved     = Text(p, McpAudit.Fields.Saved),
                        client    = Text(p, McpAudit.Fields.Client),
                        maskedBy  = p is not null && p.TryGetValue(McpAudit.Fields.MaskedBy, out object? by) ? by : null,
                    });
                }
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(
                    new { error = $"The query exceeded its {gate.Budget.TotalSeconds:0}s budget. Narrow the time range." },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }

            return Results.Ok(new { calls, more });
        });
    }

    // ── Shapes ────────────────────────────────────────────────────────────────

    private static object Describe(McpStore store, McpSignals kept)
    {
        var snapshot = store.Current;
        var settings = snapshot.Settings;
        return new
        {
            path            = McpAuth.Path,
            enabled         = settings.Enabled,
            // False: the endpoint is closed, switched on or not, until the old master key is back or
            // the secret is made anew (POST /secret/rotate).
            secretReadable  = snapshot.SecretReadable,
            // The signals this server keeps: a tool of another one is offered to no profile.
            signals         = McpSignalNames.List(kept),
            secretCreatedAt = store.SecretCreatedAt.ToString("O"),
            limits          = new
            {
                responseBudgetTokens = settings.ResponseBudgetTokens,
                maxWindowMinutes     = settings.MaxWindowMinutes,
                maxEvents            = settings.MaxEvents,
                callsPerMinute       = settings.CallsPerMinute,
                maxConcurrent        = settings.MaxConcurrent,
            },
            detectors = Detectors.Select(d => new { id = d.Id, name = d.Name, on = (settings.Detectors & d.Flag) != 0 }),
            tools     = BuiltInTools.All.Select(t => BuiltInDto(t, settings, kept)),
        };
    }

    private static object BuiltInDto(ToolDefinition t, McpSettings settings, McpSignals kept) => new
    {
        name            = t.Name,
        title           = t.Title,
        description     = t.Description,
        takesFreeFilter = t.TakesFreeFilter,
        signal          = McpSignalNames.Of(t.Signal),
        // What the page lists it under, and switches on and off as one: its signal, for the tools that read one.
        group           = t.Group,
        // It leaves something behind for people.
        writes          = t.Writes,
        // Switched on in a new profile — the log tools. The trace tools are each profile's own choice.
        defaultOn       = t.DefaultOn,
        // False when the server keeps no data of the tool's signal (tracing switched off).
        available       = (t.Signal & kept) != 0,
        // Switched off here, a built-in tool is offered to no profile, whatever the profile says.
        enabled         = !settings.DisabledTools.Contains(t.Name, StringComparer.Ordinal),
    };

    private static object ToolDto(McpPublishedTool t) => new
    {
        id          = t.Id,
        name        = t.Name,
        description = t.Description,
        parameters  = t.Parameters.Select(static p => new
        {
            name        = p.Name,
            type        = p.Type,
            required    = p.Required,
            description = p.Description,
            values      = p.Values,
            @default    = p.Default,
        }),
        filter               = t.Filter,
        fields               = t.Fields,
        defaultWindowMinutes = t.DefaultWindowMinutes,
        maxEvents            = t.MaxEvents,
        order                = t.OldestFirst ? "oldest" : "newest",
        published            = t.Published,
        profiles             = t.Profiles,
        // Saved under a name a built-in tool has had since: a profile granted this tool is
        // offered it, and not the built-in one (McpToolHost.PublishedUnder).
        sharesBuiltInName    = BuiltInTools.Find(t.Name) is not null,
        createdBy            = t.CreatedBy,
        createdAt            = t.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        updatedAt            = t.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        inputSchema          = PublishedToolBinder.InputSchema(t),
    };

    /// <summary>The tool a request describes; <paramref name="existing"/> keeps its id and its history.</summary>
    private static McpPublishedTool ToTool(McpToolRequest body, McpPublishedTool? existing, string createdBy) => new()
    {
        Id          = existing?.Id ?? Guid.NewGuid().ToString("N"),
        Name        = body.Name?.Trim() ?? "",
        Description = body.Description?.Trim() ?? "",
        Parameters  = [.. (body.Parameters ?? []).Select(static p => new McpToolParameter
        {
            Name        = p.Name?.Trim() ?? "",
            Type        = p.Type?.Trim().ToLowerInvariant() is { Length: > 0 } type ? type : McpToolParameter.String,
            Required    = p.Required ?? false,
            Description = p.Description?.Trim() ?? "",
            Values      = [.. (p.Values ?? []).Select(static v => v.Trim()).Where(static v => v.Length > 0)],
            Default     = string.IsNullOrWhiteSpace(p.Default) ? null : p.Default.Trim(),
        })],
        Filter               = body.Filter?.Trim() ?? "",
        Fields               = body.Fields ?? [],
        DefaultWindowMinutes = Math.Clamp(body.DefaultWindowMinutes ?? 60, 1, 366 * 24 * 60),
        MaxEvents            = Math.Clamp(body.MaxEvents ?? 200, 1, 5_000),
        OldestFirst          = string.Equals(body.Order, "oldest", StringComparison.OrdinalIgnoreCase),
        Published            = body.Published ?? false,
        Profiles             = body.Profiles ?? [],
        CreatedBy            = createdBy,
        CreatedAt            = existing?.CreatedAt ?? DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// The 400 for a definition that cannot be saved: a rule of the definition itself, or a
    /// filter that reads a hidden field in a way no AI call may.
    /// </summary>
    private static IResult? CheckTool(McpPublishedTool tool, McpStore store)
    {
        var snapshot = store.Current;
        if (PublishedToolBinder.Validate(tool, snapshot.Tools) is { } problem) return Invalid(problem.Error, problem.Field);
        foreach (string id in tool.Profiles)
            if (snapshot.FindProfile(id) is null) return Invalid($"There is no profile with the id '{id}'.", "profiles");

        // With sample values in place of the parameters: the question is about the filter's
        // shape, which no argument can change.
        var sample = PublishedToolBinder.Bind(tool, PublishedToolBinder.SampleArguments(tool));
        if (sample.Error is { } unbound) return Invalid(unbound, "filter");
        return FilterGuard.Prepare(sample.Filter, snapshot.Standard, new TokenVault()).Error is { } refusal
            ? Invalid(refusal, "filter")
            : null;
    }

    /// <summary>
    /// The 503 of what shows an answer as the AI would be given it — the preview, a tool's test run —
    /// while the secret of its tokens cannot be read: the AI is given none, and there is none to show.
    /// </summary>
    private static IResult NoTokens() =>
        Results.Json(new { error = McpStore.UnreadableSecret }, statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>What an answer hid, by what hid it: the three groups, each by field path or detector id.</summary>
    private static object MaskedByDto(MaskStats stats) => new
    {
        rules     = stats.ByRule,
        strict    = stats.ByStrict,
        detectors = stats.ByDetector,
    };

    private static void WriteCounts(Utf8JsonWriter w, string group, IReadOnlyDictionary<string, int> counts)
    {
        w.WriteStartObject(group);
        foreach (var (what, count) in counts) w.WriteNumber(what, count);
        w.WriteEndObject();
    }

    /// <summary>The calls of a window, added up as they are read.</summary>
    private sealed class CallSummary
    {
        private readonly HashSet<string> _profiles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _statuses  = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _signals   = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _refusals  = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _rules     = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _detectors = new(StringComparer.Ordinal);
        private readonly List<long> _eventsPerCall = [];
        private long _events, _masked, _byRules, _byStrict, _byDetectors;

        /// <summary>
        /// The refusals past a profile's minute, by profile and minute: how many of them were
        /// written down, and the highest number any of those records carries. Only the 1st,
        /// 2nd, 4th, 8th… are recorded (McpAudit.Keeps), so the last record of a minute says
        /// how many there were at least, and the records themselves say far fewer.
        /// </summary>
        private readonly Dictionary<(string Profile, long Minute), (int Records, long Most)> _pastTheMinute = [];

        public int Calls { get; private set; }

        public void Add(LogEvent ev)
        {
            var p = ev.Properties;
            Calls++;
            string? profile = Text(p, McpAudit.Fields.ProfileId);
            if (profile is { Length: > 0 }) _profiles.Add(profile);
            Bump(_statuses, Text(p, McpAudit.Fields.Status) ?? "", 1);
            Bump(_signals, SignalOf(p), 1);
            if (Number(p, McpAudit.Fields.Repeats) is { } nth and > 0)
            {
                var minute = (profile ?? "", ev.Timestamp.UtcTicks / TimeSpan.TicksPerMinute);
                var seen = _pastTheMinute.GetValueOrDefault(minute);
                _pastTheMinute[minute] = (seen.Records + 1, Math.Max(seen.Most, nth));
            }
            else if (Text(p, McpAudit.Fields.RefusalKind) is { Length: > 0 } kind) Bump(_refusals, kind, 1);

            long events = Number(p, McpAudit.Fields.Events) ?? 0;
            _events += events;
            if (events > 0) _eventsPerCall.Add(events);

            _masked += Number(p, McpAudit.Fields.Masked) ?? 0;
            if (p is null || !p.TryGetValue(McpAudit.Fields.MaskedBy, out object? by) || by is not Dictionary<string, object?> groups) return;
            _byRules     += Sum(groups, McpAudit.Fields.Rules,     into: null);
            _byStrict    += Sum(groups, McpAudit.Fields.Strict,    into: null);
            _byDetectors += Sum(groups, McpAudit.Fields.Detectors, into: _detectors);
            Sum(groups, McpAudit.Fields.RuleIds, into: _rules);
        }

        private static long Sum(Dictionary<string, object?> groups, string group, Dictionary<string, long>? into)
        {
            if (!groups.TryGetValue(group, out object? value) || value is not Dictionary<string, object?> counts) return 0;
            long sum = 0;
            foreach (string key in counts.Keys)
            {
                if (Number(counts, key) is not { } n) continue;
                sum += n;
                if (into is not null) Bump(into, key, n);
            }
            return sum;
        }

        private static void Bump(Dictionary<string, long> counts, string key, long by) =>
            counts[key] = counts.GetValueOrDefault(key) + by;

        /// <summary>The middle of the calls that returned events at all: an overview or a table returns none.</summary>
        private long? MedianEvents()
        {
            if (_eventsPerCall.Count == 0) return null;
            _eventsPerCall.Sort();
            return _eventsPerCall[_eventsPerCall.Count / 2];
        }

        public object ToDto(int hours, bool partial)
        {
            // A refusal past the minute is counted by what its minute's last record says, not by
            // how many records the minute left: twenty such refusals are five records.
            long pastTheMinute = 0, unrecorded = 0;
            foreach (var (records, most) in _pastTheMinute.Values)
            {
                pastTheMinute += Math.Max(most, records);
                unrecorded    += Math.Max(most - records, 0);
            }
            if (pastTheMinute > 0) Bump(_refusals, McpAudit.NameOf(RefusalKind.Limit), pastTheMinute);

            return new
            {
                hours,
                partial,
                // The calls that were written down. Beside them, at least `unrecorded` more were
                // refused past a profile's minute and are known of only by the count their minute's
                // records carry — "at least", because the count is the last one recorded.
                calls        = Calls,
                unrecorded,
                // True when any refusal past a profile's minute is in the window. Then every count
                // it is part of is a floor, `unrecorded` 0 included: a minute whose last record is
                // its 2nd refusal may have had a 3rd, which no record holds.
                thinned      = pastTheMinute > 0,
                profiles     = _profiles.Count,
                events       = _events,
                medianEvents = MedianEvents(),
                masked       = _masked,
                maskedBy     = new { rules = _byRules, strict = _byStrict, detectors = _byDetectors },
                statuses     = _statuses,
                // The calls by the signal they read: logs, traces, metrics.
                signals      = _signals,
                refusals     = _refusals,
                // Hidden values by the rule that hid them (rule id) and by detector (detector id).
                rules        = _rules,
                detectors    = _detectors,
            };
        }
    }

    private static object ProfileDto(McpProfile p, McpSnapshot snapshot) => new
    {
        id               = p.Id,
        name             = p.Name,
        description      = p.Description,
        // As for the ingest keys: a prefix of the hash, enough to tell two keys apart.
        keyPreview       = p.KeyHash[..8] + "…",
        toolsMode        = Camel(p.ToolsMode.ToString()),
        tools            = p.Tools,
        services         = p.Services,
        maskingMode      = Camel(p.MaskingMode.ToString()),
        freeFilters      = p.FreeFilters,
        maxEvents        = p.MaxEvents,
        maxWindowMinutes = p.MaxWindowMinutes,
        callsPerMinute   = p.CallsPerMinute,
        // The saved tools that name this profile, drafts included; a draft is granted and not yet offered.
        publishedTools   = snapshot.Tools.Where(t => t.Profiles.Contains(p.Id, StringComparer.Ordinal)).Select(static t => t.Id),
        createdBy        = p.CreatedBy,
        createdAt        = p.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        lastCallAt       = p.LastCallUnixMs == 0
                               ? null
                               : DateTimeOffset.FromUnixTimeMilliseconds(p.LastCallUnixMs).ToString("O", CultureInfo.InvariantCulture),
    };

    private static object RuleDto(McpMaskRule r) => new
    {
        id       = r.Id,
        field    = r.Field,
        services = r.Services,
        action   = Camel(r.Action.ToString()),
        signals  = McpSignalNames.List(r.Signals),
    };

    /// <summary>
    /// The validated input, or the 400 that says which field is wrong. A member the body leaves
    /// out stays null in the input, and the store leaves it as it is; only a new profile has to
    /// be given a name.
    /// </summary>
    private static IResult? ToInput(McpProfileRequest body, McpSnapshot snapshot, bool creating, out McpProfileInput? input)
    {
        input = null;
        if (creating || body.Name is not null)
        {
            if (string.IsNullOrWhiteSpace(body.Name)) return Invalid("Name is required.", "name");
            if (body.Name.Length > 100)               return Invalid("Name is at most 100 characters.", "name");
        }

        McpToolsMode? toolsMode = null;
        if (body.ToolsMode is not null)
        {
            if (!TryName(body.ToolsMode, out McpToolsMode named)) return Invalid("toolsMode is builtInAndPublished or publishedOnly.", "toolsMode");
            toolsMode = named;
        }
        McpMaskingMode? maskingMode = null;
        if (body.MaskingMode is not null)
        {
            if (!TryName(body.MaskingMode, out McpMaskingMode named)) return Invalid("maskingMode is standard or strict.", "maskingMode");
            maskingMode = named;
        }

        if (body.Tools is not null)
            foreach (string tool in body.Tools)
                if (BuiltInTools.Find(tool) is null) return Invalid($"'{tool}' is not a tool.", "tools");

        if (body.PublishedTools is not null)
            foreach (string id in body.PublishedTools)
                if (!snapshot.Tools.Any(t => t.Id == id)) return Invalid($"There is no published tool with the id '{id}'.", "publishedTools");

        input = new McpProfileInput
        {
            Name             = body.Name,
            Description      = body.Description,
            ToolsMode        = toolsMode,
            Tools            = body.Tools,
            Services         = body.Services,
            MaskingMode      = maskingMode,
            FreeFilters      = body.FreeFilters,
            MaxEvents        = body.MaxEvents,
            MaxWindowMinutes = body.MaxWindowMinutes,
            CallsPerMinute   = body.CallsPerMinute,
            PublishedTools   = body.PublishedTools,
        };
        return null;
    }

    /// <summary>
    /// The rule a request describes, or why it cannot be one. The signals it names, as named — on
    /// @name too: in traces such a rule judges the span's name, in logs the property of that name.
    /// </summary>
    private static IResult? ToRule(McpRuleRequest body, out MaskAction action, out McpSignals? signals)
    {
        action  = MaskAction.Hash;
        signals = null;
        if (string.IsNullOrWhiteSpace(body.Field)) return Invalid("Field is required.", "field");
        if (body.Field.Length > 200)               return Invalid("Field is at most 200 characters.", "field");
        if (body.Action is not null && !TryName(body.Action, out action))
            return Invalid("action is hash, remove, keepLast4 or keep.", "action");

        if (body.Signals is { } names)
        {
            var named = McpSignals.None;
            foreach (string name in names)
            {
                if (!McpSignalNames.TryParse(name, out var one)) return Invalid($"'{name}' is not a signal: logs, traces or metrics.", "signals");
                named |= one;
            }
            if (named == McpSignals.None) return Invalid("A rule applies to at least one of logs, traces and metrics.", "signals");
            signals = named;
        }
        return null;
    }

    /// <summary>
    /// An enum value by its NAME, whatever its case. <c>Enum.TryParse</c> also reads a number —
    /// "2" is a value of every enum as far as it is concerned, defined or not — and a masking
    /// mode that silently became another one is not a typo to pass over.
    /// </summary>
    private static bool TryName<T>(string text, out T value) where T : struct, Enum
    {
        text = text.Trim();
        foreach (string name in Enum.GetNames<T>())
            if (name.Equals(text, StringComparison.OrdinalIgnoreCase))
            {
                value = Enum.Parse<T>(name);
                return true;
            }
        value = default;
        return false;
    }

    private static IResult Invalid(string error, string field) => Results.BadRequest(new { error, field });

    private static IResult Busy(HttpContext ctx)
    {
        ctx.Response.Headers.RetryAfter = "5";
        return Results.Json(new { error = "Too many searches are running. Try again in a moment." },
                            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static CancellationTokenSource Deadline(ISearchGate gate, CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        if (gate.Budget > TimeSpan.Zero) cts.CancelAfter(gate.Budget);
        return cts;
    }

    private static bool TryInstant(string? raw, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrEmpty(raw)) return true;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)) return false;
        value = parsed.ToUniversalTime();
        return true;
    }

    private static string? Text(Dictionary<string, object?>? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out object? value) ? value?.ToString() : null;

    /// <summary>The signal a recorded call read; a record from before there were other signals was a log call.</summary>
    private static string SignalOf(Dictionary<string, object?>? properties) =>
        Text(properties, McpAudit.Fields.Signal) is { Length: > 0 } signal ? signal : McpSignalNames.Logs;

    // ── The span preview ──────────────────────────────────────────────────────

    /// <summary>
    /// One stored span next to the same span as a trace answer would carry it: its name and each
    /// attribute — stored, sent, and what hid what was sent. For the profile chosen, its mode and
    /// its services, or else for a mode. It returns the span as stored, so it is an admin's.
    /// </summary>
    private static async Task<IResult> PreviewSpanAsync(
        HttpContext ctx, McpPreviewRequest body, McpSnapshot snapshot, McpProfile? profile, bool strict, ISearchGate gate)
    {
        if (ctx.RequestServices.GetService<ITraceProvider>() is not { } traces)
            return Invalid("Tracing is switched off on this server, so there are no spans to preview.", "signal");
        if (traces.Availability == QueryAvailability.Closed) return TraceStoreClosed();

        var policy = profile is not null ? snapshot.PolicyFor(profile, McpSignals.Traces)
                   : strict ? snapshot.TracesStrict : snapshot.TracesStandard;

        TraceId traceId = default;
        SpanId? wanted = null;
        SpanPredicate? predicate = null;
        if (!string.IsNullOrWhiteSpace(body.Trace))
        {
            if (!TraceId.TryParseHex(body.Trace.Trim(), out traceId) || traceId.IsEmpty)
                return Invalid("trace is a trace id: 32 hex digits.", "trace");
            if (!string.IsNullOrWhiteSpace(body.Span))
            {
                if (!SpanId.TryParseHex(body.Span.Trim(), out var spanId) || spanId.IsEmpty)
                    return Invalid("span is a span id: 16 hex digits.", "span");
                wanted = spanId;
            }
        }
        else
        {
            predicate = TruePredicate.Instance;
            if (!string.IsNullOrWhiteSpace(body.Query))
            {
                string text = body.Query.Trim();
                if (!text.StartsWith('{')) text = string.Concat("{ ", text, " }");
                try { predicate = TraceQLParser.Parse(text); }
                catch (TraceQLException e) { return Invalid($"Invalid TraceQL: {e.Message}", "query"); }
            }
            // A span the profile's answers could hold: one of its services. A query on a service it
            // does not see selects nothing, and is answered so without a read, as a search is.
            if (profile is not null)
            {
                predicate = TraceGuard.Compose(predicate, profile, service: null);
                if (TraceGuard.AsksForAnUnseenService(predicate, profile)) predicate = null;
            }
        }

        using var deadline = Deadline(gate, ctx.RequestAborted);
        SpanRecord? span = null;
        // A read the budget (or a file that would not read) stopped before its end: then "not
        // found" is not known, and the answer says so.
        bool partial = false;
        try
        {
            if (predicate is not null)
            {
                // Paged down the day: one page of the executor is not the window.
                var now = DateTimeOffset.UtcNow;
                var (row, cut) = await TraceTools.NewestMatchAsync(traces, predicate, now.AddDays(-1), now, deadline.Token);
                partial = cut;
                if (row is not null
                    && TraceId.TryParseHex(row.TraceId, out traceId)
                    && SpanId.TryParseHex(row.SpanId, out var matched))
                    wanted = matched;
            }
            if (!traceId.IsEmpty)
                await foreach (var s in traces.GetTraceAsync(traceId, deadline.Token))
                {
                    if (profile is not null && !FilterGuard.MaySee(profile, s.ServiceName)) continue;
                    if (wanted is { } id)
                    {
                        if (s.SpanId.Equals(id)) { span = s; break; }
                        continue;
                    }
                    // No span named: the trace's root, or else its first span.
                    if (span is null || (s.ParentSpanId.IsEmpty && !span.ParentSpanId.IsEmpty)) span = s;
                }
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { partial = true; }
        catch (TraceQLException e)
        {
            // A query that parsed and could not be run to its end — a regular expression past its
            // clock on one value, or its pages' matches past their budget: the query's fault, said at
            // the query as a parse error is, in the engine's words. The admin wrote the query, and
            // the profile's scope joined to it holds no pattern (TraceGuard.ScopeHoldsPattern).
            return Invalid($"TraceQL error: {e.Message}", "query");
        }
        // A store that shut down while it was read answers empty: "not found" would be untrue.
        if (traces.Availability == QueryAvailability.Closed) return TraceStoreClosed();

        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("signal", McpSignalNames.Traces);
            w.WriteBoolean("found", span is not null);
            w.WriteBoolean("partial", partial);
            if (span is not null)
            {
                var total = new MaskStats();
                w.WriteString("traceId", span.TraceId.ToString());
                w.WriteString("spanId", span.SpanId.ToString());
                w.WriteString("service", span.ServiceName);
                // As the traces API gives them (TraceQueryEndpointMapper.WriteSpan), and as no
                // rule changes them: what tells the span apart in its trace while its name is hidden.
                w.WriteNumber("startTimeUnixNano", span.StartTimeUnixNano);
                w.WriteNumber("durationNanos", span.DurationNanos);
                w.WriteString("kind", span.Kind.ToString());
                w.WriteString("status", span.Status.ToString());

                var nameStats = new MaskStats();
                w.WriteStartObject("name");
                w.WriteString("stored", span.Name);
                w.WriteString("sent", policy.MaskName(span.Name, span.ServiceName, nameStats));
                WriteBy(w, nameStats);
                w.WriteEndObject();
                total.Merge(nameStats);

                var entries = new List<SpanAttributeEntry>();
                bool readable = SpanAttributeReading.TryReadEffective(SpanAttributeReading.BlobOf(span), entries);
                if (!readable) w.WriteBoolean("attributesUnreadable", true);
                w.WriteStartArray("attributes");
                foreach (var entry in entries)
                {
                    var own   = new MaskStats(total);
                    var cells = policy.MaskAttributes([entry], span.ServiceName, own);
                    w.WriteStartObject();
                    w.WriteString("key", entry.Key);
                    w.WriteString("stored", StoredText(entry.Value));
                    // Null for an attribute the answer leaves out (a remove rule).
                    if (cells.Count > 0)
                    {
                        w.WriteString("name", cells[0].Name);
                        w.WriteString("sent", cells[0].Value);
                    }
                    else
                    {
                        w.WriteNull("name");
                        w.WriteNull("sent");
                    }
                    WriteBy(w, own);
                    w.WriteEndObject();
                    total.Merge(own);
                }
                w.WriteEndArray();

                w.WriteStartObject("masked");
                w.WriteNumber("total", total.Total);
                WriteCounts(w, McpAudit.Fields.Rules,     total.ByRule);
                WriteCounts(w, McpAudit.Fields.Strict,    total.ByStrict);
                WriteCounts(w, McpAudit.Fields.Detectors, total.ByDetector);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return Results.Bytes(buffer.WrittenMemory, "application/json; charset=utf-8");
    }

    private static IResult TraceStoreClosed() => Results.Json(
        new { error = "The trace store has shut down and cannot answer. Traces are available again once the server has restarted." },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// What hid a sent value, each once: <c>rule:&lt;id&gt;</c>, <c>strict</c>, <c>detector:&lt;id&gt;</c>.
    /// Empty when it went as stored. A map or a list can have parts hidden by more than one.
    /// </summary>
    private static void WriteBy(Utf8JsonWriter w, MaskStats stats)
    {
        w.WriteStartArray("by");
        foreach (string id in stats.RuleHits.Keys) w.WriteStringValue("rule:" + id);
        if (stats.ByRule.Count > 0 && stats.RuleHits.Count == 0) w.WriteStringValue("rule");
        if (stats.ByStrict.Count > 0) w.WriteStringValue("strict");
        foreach (string id in stats.ByDetector.Keys) w.WriteStringValue("detector:" + id);
        w.WriteEndArray();
    }

    /// <summary>A stored attribute value as text: a string as itself, anything else as JSON.</summary>
    private static string StoredText(ReadOnlyMemory<byte> value)
    {
        try
        {
            var reader = new MessagePack.MessagePackReader(value);
            return reader.NextMessagePackType == MessagePack.MessagePackType.String
                ? reader.ReadString() ?? ""
                : MessagePack.MessagePackSerializer.ConvertToJson(value);
        }
        catch (Exception)
        {
            return "(unreadable)";
        }
    }

    private static long? Number(Dictionary<string, object?>? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out object? value) ? value switch
        {
            long l   => l,
            int i    => i,
            ulong u  => (long)u,
            double d => (long)d,
            _        => null,
        } : null;

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}

internal sealed record McpSettingsRequest(
    bool? Enabled = null, string[]? Detectors = null, int? ResponseBudgetTokens = null, int? MaxWindowMinutes = null,
    int? MaxEvents = null, int? CallsPerMinute = null, int? MaxConcurrent = null, string[]? DisabledTools = null);

internal sealed record McpProfileRequest(
    string? Name = null, string? Description = null, string? ToolsMode = null, string[]? Tools = null,
    string[]? Services = null, string? MaskingMode = null, bool? FreeFilters = null,
    int? MaxEvents = null, int? MaxWindowMinutes = null, int? CallsPerMinute = null, string[]? PublishedTools = null);

internal sealed record McpRuleRequest(string? Field = null, string[]? Services = null, string? Action = null, string[]? Signals = null);

/// <summary>
/// What to preview. Logs (the default <paramref name="Signal"/>): the newest event of a filter. Traces:
/// a span of <paramref name="Trace"/> — <paramref name="Span"/>, or the trace's root — or else of the
/// newest trace a TraceQL <paramref name="Query"/> finds.
/// </summary>
internal sealed record McpPreviewRequest(
    string? ProfileId = null, string? Mode = null, string? Filter = null,
    string? Signal = null, string? Query = null, string? Trace = null, string? Span = null);

internal sealed record McpToolParameterRequest(
    string? Name = null, string? Type = null, bool? Required = null, string? Description = null,
    string[]? Values = null, string? Default = null);

internal sealed record McpToolRequest(
    string? Name = null, string? Description = null, McpToolParameterRequest[]? Parameters = null, string? Filter = null,
    string[]? Fields = null, int? DefaultWindowMinutes = null, int? MaxEvents = null, string? Order = null,
    bool? Published = null, string[]? Profiles = null);

internal sealed record McpToolTestRequest(
    McpToolRequest? Tool = null, string? Id = null, string? ProfileId = null, JsonElement? Arguments = null);
