using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp.Tools;
using Ameto.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Ameto.Mcp;

/// <summary>
/// Answers <c>tools/list</c> and <c>tools/call</c>. The protocol around them — two generations
/// of it — is the SDK's; this class is where a request stops being a protocol message and
/// becomes a profile asking for something.
///
/// <para>The tool list is built per request from the profile the key belongs to. Nothing is
/// registered at start-up and nothing is compiled in per tool, which is what makes a tool
/// published in the UI appear without a restart: the next <c>tools/list</c> simply includes it.
/// The list says how long it may be cached and that it is this caller's own.</para>
/// </summary>
internal sealed class McpToolHost(
    McpStore store, LogTools tools, TraceTools traces, MetricTools metrics, SavedQueryTools queries, AlertTools alerts, McpAudit audit, McpCallLimiter limiter, ISearchGate gate,
    StorageEngine storage, [FromKeyedServices(McpToolHost.ClockKey)] TimeProvider clock, ILogger<McpToolHost> logger)
{
    /// <summary>
    /// The key of the clock a call takes its "now" from: the instant a relative time window is
    /// resolved against, the one the call is counted at in its profile's minute, the one a refusal
    /// over that minute is recorded at — any other call is recorded at the moment its record is
    /// written (<see cref="McpAudit.Record"/>) —, and the one its profile is marked as last used at
    /// (<see cref="McpStore.Touch"/>). The editor's test run of a tool takes its now from it too
    /// (<see cref="TestAsync"/>). <see cref="TimeProvider.System"/>, and in tests a clock they set.
    /// </summary>
    public const string ClockKey = "ameto-mcp-clock";

    /// <summary>
    /// The signals this server keeps, and so the ones a built-in tool may be offered for: logs
    /// always, traces and metrics unless they are switched off (<c>Ameto:Tracing:Enabled</c>,
    /// <c>Ameto:Metrics:Enabled</c>) — and the alerts, unless they are.
    /// </summary>
    public McpSignals Kept => McpSignals.Logs
        | (traces.Enabled  ? McpSignals.Traces  : McpSignals.None)
        | (metrics.Enabled ? McpSignals.Metrics : McpSignals.None)
        | (alerts.Enabled  ? McpSignals.Alerts  : McpSignals.None);

    /// <summary>
    /// The server's instructions for a profile: the part of each signal it is offered a tool of.
    /// Read when a session opens (and on every request of a client without one), so a profile
    /// that is offered no trace tool is told nothing about traces.
    /// </summary>
    public string InstructionsFor(McpProfile profile, McpSnapshot snapshot)
    {
        var  offered      = McpSignals.None;
        bool spanQueries  = false;
        bool savesQueries = false, hasAlerts = false, proposes = false;
        foreach (var tool in Offered(profile, snapshot, Kept))
        {
            if (ReadsASignal(tool)) offered |= tool.Signal;
            spanQueries  |= ReferenceEquals(tool, BuiltInTools.QueryOfSpans);
            savesQueries |= ReferenceEquals(tool, SavesQueries);
            hasAlerts    |= tool.Signal == McpSignals.Alerts;
            proposes     |= tool.Name == BuiltInTools.AlertsCreate;
        }
        return BuiltInTools.InstructionsFor(offered, spanQueries, savesQueries, hasAlerts, proposes);
    }

    /// <summary>How long a client may keep a tool list before asking again.</summary>
    private static readonly TimeSpan ListLifetime = TimeSpan.FromSeconds(60);

    /// <summary>How long a call waits for one of the AI places before it is refused.</summary>
    private static readonly TimeSpan PlaceWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The length of the arguments as JSON, near enough, without writing them out: a call far
    /// past the limit is measured and refused, not copied first.
    /// </summary>
    private static long ArgumentsLength(Dictionary<string, JsonElement> arguments)
    {
        long length = 2;
        foreach (var (name, value) in arguments)
            length += name.Length + 4 + System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value).Length;
        return length;
    }

    /// <summary>A tool's name as an answer and the record may carry it: a name is at most 64 characters.</summary>
    private static string Shown(string name) =>
        name.Length <= McpAudit.MaxNameChars ? name : string.Concat(name.AsSpan(0, McpAudit.MaxNameChars), "…");

    /// <summary>The arguments as the client sent them, for the audit record.</summary>
    private static string ArgumentsJson(Dictionary<string, JsonElement> arguments)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
               {
                   Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in arguments)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// True when the profile is offered this built-in tool: switched on for the server, switched
    /// on for the profile, not one the profile's own settings withdraw, and of a signal the server
    /// keeps (<paramref name="kept"/>) — a server with tracing switched off offers no trace tool.
    /// </summary>
    internal static bool OffersBuiltIn(McpProfile profile, ToolDefinition tool, McpSettings settings, McpSignals kept) =>
        profile.ToolsMode != McpToolsMode.PublishedOnly
        && (tool.Signal & kept) != 0
        && (!tool.TakesFreeFilter || profile.FreeFilters)
        && profile.Tools.Contains(tool.Name, StringComparer.Ordinal)
        && !settings.DisabledTools.Contains(tool.Name, StringComparer.Ordinal);

    /// <summary>
    /// True when a query of the profile (<see cref="BuiltInTools.Query"/>) may read spans: it is offered
    /// <see cref="BuiltInTools.TracesSearch"/> too, the tool that takes a filter over them. So nobody is given the traces
    /// by a log tool, and there is no switch of its own for it.
    /// </summary>
    internal static bool MayQuerySpans(McpProfile profile, McpSnapshot snapshot, McpSignals kept) =>
        OffersBuiltIn(profile, BuiltInTools.Find(BuiltInTools.TracesSearch)!, snapshot.Settings, kept)
        && PublishedUnder(BuiltInTools.TracesSearch, profile, snapshot) is null;

    private static readonly ToolDefinition SavesQueries = BuiltInTools.Find(BuiltInTools.QueriesSave)!;

    /// <summary>Whether a tool reads what services sent, and not what is kept here for people.</summary>
    private static bool ReadsASignal(ToolDefinition tool) => tool.Signal != McpSignals.Alerts && tool.Group == McpSignalNames.Of(tool.Signal);

    /// <summary>
    /// True when the profile is offered a built-in tool that reads the logs. A query over events is saved by such a profile
    /// alone, as one over spans is by one with <see cref="MayQuerySpans"/>: a tool that saves opens no signal.
    /// </summary>
    internal static bool ReadsLogs(McpProfile profile, McpSnapshot snapshot, McpSignals kept) =>
        BuiltInTools.All.Any(tool => tool.Signal == McpSignals.Logs && ReadsASignal(tool)
            && OffersBuiltIn(profile, tool, snapshot.Settings, kept) && PublishedUnder(tool.Name, profile, snapshot) is null);

    /// <summary>True when the profile is offered the tool that reads metrics: what an alert rule over them is read and proposed by.</summary>
    internal static bool ReadsMetrics(McpProfile profile, McpSnapshot snapshot, McpSignals kept) =>
        OffersBuiltIn(profile, BuiltInTools.Find(BuiltInTools.MetricsCatalog)!, snapshot.Settings, kept)
        && PublishedUnder(BuiltInTools.MetricsCatalog, profile, snapshot) is null;

    /// <summary>
    /// The published tool <paramref name="profile"/> was granted under <paramref name="name"/>, if
    /// any. It wins over a built-in tool of the same name: a tool saved before a later build gave
    /// its name to a built-in one (as the trace tools' names were given) was there first, and the
    /// clients of the profiles granted it know it by that name. Such a profile is not offered the
    /// built-in tool, so its list never holds one name twice, and a call runs the tool the list showed.
    /// </summary>
    internal static McpPublishedTool? PublishedUnder(string name, McpProfile profile, McpSnapshot snapshot) =>
        snapshot.FindTool(name) is { } tool && tool.OfferedTo(profile) ? tool : null;

    /// <summary>
    /// The tools a profile is offered, in the order they are listed: the built-in ones it has
    /// switched on, then the published ones it was granted. Built from the database rows as they
    /// are at this moment — which is all there is to a tool being "created dynamically".
    /// </summary>
    internal static IEnumerable<ToolDefinition> Offered(McpProfile profile, McpSnapshot snapshot, McpSignals kept)
    {
        foreach (var tool in BuiltInTools.All)
            if (OffersBuiltIn(profile, tool, snapshot.Settings, kept) && PublishedUnder(tool.Name, profile, snapshot) is null)
                yield return tool.Name == BuiltInTools.Query && MayQuerySpans(profile, snapshot, kept) ? BuiltInTools.QueryOfSpans : tool;

        foreach (var tool in snapshot.Tools)
            if (tool.OfferedTo(profile))
                yield return new ToolDefinition(tool.Name, tool.Name, tool.Description, PublishedToolBinder.InputSchema(tool))
                {
                    Signal = McpSignals.Logs,   // a published tool is a saved log filter
                };
    }

    public ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct)
    {
        var snapshot = store.Current;
        var profile  = ProfileOf(request.User, snapshot);
        var list = new List<Tool>();
        foreach (var definition in Offered(profile, snapshot, Kept))
            list.Add(new Tool
            {
                Name        = definition.Name,
                Title       = definition.Title,
                Description = definition.Description,
                InputSchema = definition.InputSchema,
                Annotations = new ToolAnnotations { Title = definition.Title, ReadOnlyHint = !definition.Writes, OpenWorldHint = false },
            });

        return ValueTask.FromResult(new ListToolsResult
        {
            Tools      = list,
            TimeToLive = ListLifetime,
            CacheScope = CacheScope.Private,
        });
    }

    public async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var snapshot = store.Current;
        var profile  = ProfileOf(request.User, snapshot);
        string name  = request.Params?.Name ?? "";

        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.Params?.Arguments is { } sent)
            foreach (var (key, value) in sent) arguments[key] = value;

        long started = Stopwatch.GetTimestamp();
        var  now     = clock.GetUtcNow();

        // A name is a published tool the profile was granted, or else a built-in one it has
        // switched on: the tool a call runs is the one its list showed under that name.
        var published = PublishedUnder(name, profile, snapshot);
        var builtIn   = published is null ? BuiltInTools.Find(name) : null;
        bool offered  = published is not null
                     || builtIn is not null && OffersBuiltIn(profile, builtIn, snapshot.Settings, Kept);

        // The signal the call reads. A published tool is a saved log filter, and a name nobody
        // has is recorded with the logs, where every call was before there were other signals.
        var signal = builtIn?.Signal ?? McpSignals.Logs;

        // EVERY call counts against the profile's minute, the ones that will be refused
        // included: a call that asks for a tool nobody has is still a call, and each call is a
        // line in the record. Only what comes after the minute is spent is not counted — and
        // that is thinned on its way into the record (see McpAudit.Keeps).
        long argumentsLength = ArgumentsLength(arguments);
        ToolResult result;
        int repeats = 0;
        if (!limiter.TryCount(profile.Id, Math.Min(profile.CallsPerMinute, snapshot.Settings.CallsPerMinute),
                              now.ToUnixTimeMilliseconds(), out int retryAfter, out repeats))
            result = ToolResult.Refused(RefusalKind.Limit, $"This profile has made its calls for this minute. Try again in {retryAfter} s.");
        else if (!offered)
            result = ToolResult.Refused(RefusalKind.Scope, $"The tool '{Shown(name)}' is not offered to this profile.");
        else if (argumentsLength > McpAudit.MaxArgumentChars)
            // What a call may carry is what the record keeps of it, whole: there is no part of
            // an argument past the record's reach to put the real question in.
            result = ToolResult.Refused(RefusalKind.Input,
                $"The arguments are {argumentsLength} characters of JSON; one call may carry at most {McpAudit.MaxArgumentChars}.");
        else if (IsClosed(signal))
            result = ToolResult.Refused(RefusalKind.Unavailable, ClosedStore(signal));
        else
            result = await RunAsync(name, published, profile, snapshot, arguments, now, ct).ConfigureAwait(false);

        if (McpAudit.Keeps(repeats))
            audit.Record(profile, Shown(name),
                argumentsLength > McpAudit.MaxArgumentChars ? $"(not kept: {argumentsLength} characters)" : ArgumentsJson(arguments),
                result, Stopwatch.GetElapsedTime(started), ClientOf(request.Server), repeats, now, ReadBy(builtIn, signal, arguments),
                ToolIdOf(name, published, snapshot));
        store.Touch(profile.Id, now);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = result.Text }],
            IsError = result.IsError,
        };
    }

    /// <summary>What a call read, as the record keeps it: one about a rule, what the rule is over; the lists of rules, the alerts.</summary>
    private static McpSignals ReadBy(ToolDefinition? tool, McpSignals signal, Dictionary<string, JsonElement> arguments) =>
        tool?.Name is BuiltInTools.AlertsPreview or BuiltInTools.AlertsCreate
        && arguments.TryGetValue("signal", out var given) && given.ValueKind == JsonValueKind.String && McpSignalNames.TryParse(given.GetString(), out var over) ? over : signal;

    /// <summary>
    /// Which tool a call by <paramref name="name"/> was to, as the record keeps it: the published
    /// tool the profile was granted under that name, else the built-in tool of that name, else a
    /// published one the profile was not granted, else <see cref="McpAudit.NoTool"/> — never
    /// nothing, which is a record an earlier build wrote.
    /// </summary>
    internal static string ToolIdOf(string name, McpPublishedTool? published, McpSnapshot snapshot) =>
        published?.Id ?? (BuiltInTools.Find(name) is not null ? McpAudit.BuiltInTool : snapshot.FindTool(name)?.Id ?? McpAudit.NoTool);

    /// <summary>Who called: the client's name and version as it gives them, and the protocol revision it speaks.</summary>
    private static string? ClientOf(McpServer? server)
    {
        if (server is null) return null;
        var info = server.ClientInfo;
        string name = info is null ? "" : string.IsNullOrEmpty(info.Version) ? info.Name : $"{info.Name} {info.Version}";
        string? protocol = server.NegotiatedProtocolVersion;
        return name.Length == 0 ? (protocol is null ? null : "MCP " + protocol)
             : protocol is null ? name : $"{name} · MCP {protocol}";
    }

    /// <summary>
    /// Runs a tool definition that is not saved yet, as <paramref name="profile"/> would get it:
    /// the editor's test run. It takes a search slot and the time budget like any call, and is
    /// neither counted against the profile's minute nor written to the record of calls — it is
    /// the admin's call, not the AI's.
    /// </summary>
    public Task<ToolResult> TestAsync(
        McpPublishedTool tool, McpProfile profile, Dictionary<string, JsonElement> arguments, CancellationToken ct) =>
        RunAsync(tool.Name, tool, profile, store.Current, arguments, clock.GetUtcNow(), ct);

    /// <summary>What a call is told when the store of its signal has shut down.</summary>
    internal static string ClosedStore(McpSignals signal) => signal switch
    {
        McpSignals.Traces  => "The trace store has shut down. Traces are available again once the server has restarted.",
        McpSignals.Metrics => "The metric store has shut down. Metrics are available again once the server has restarted.",
        _                  => "The log store has shut down. Logs are available again once the server has restarted.",
    };

    /// <summary>Whether the store of a signal has shut down. That of the logs is the last to, and nothing is read of a server past it.</summary>
    private bool IsClosed(McpSignals signal) => QueryAvailability.Closed == signal switch
    {
        McpSignals.Traces  => traces.Availability,
        McpSignals.Metrics => metrics.Availability,
        _                  => storage.Availability,
    };

    private async Task<ToolResult> RunAsync(
        string name, McpPublishedTool? published, McpProfile profile, McpSnapshot snapshot,
        Dictionary<string, JsonElement> arguments, DateTimeOffset now, CancellationToken ct)
    {
        // A published tool is a saved log filter; a built-in one says which signal it reads, or that it is about what is kept.
        var  builtIn     = published is null ? BuiltInTools.Find(name) : null;
        var  signal      = builtIn?.Signal ?? McpSignals.Logs;
        bool readsTraces = signal == McpSignals.Traces;
        bool readsStore  = builtIn is null || ReadsASignal(builtIn);

        if (!await limiter.TryEnterAsync(snapshot.Settings.MaxConcurrent, PlaceWait, ct).ConfigureAwait(false))
            return ToolResult.Refused(RefusalKind.Limit, "The server is running as many AI searches as it allows. Try again in a moment.");
        try
        {
            // The log store's searches share its slots with the Logs page. The trace engine has
            // none — the Traces page takes none either — so a trace call holds its AI place
            // only, and runs under the same time budget as every AI call. Nor does a tool take one
            // that reads no store, and a rule that is tried out takes its own (AlertSearchSlot).
            bool takesSlot = readsStore && signal == McpSignals.Logs;
            using var slot = takesSlot ? await gate.TryEnterAsync(ct).ConfigureAwait(false) : null;
            if (takesSlot && slot is null)
                return ToolResult.Refused(RefusalKind.Limit, "Too many searches are running on the server. Try again in a moment.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (gate.Budget > TimeSpan.Zero) deadline.CancelAfter(gate.Budget);
            bool TimedOut() => deadline.IsCancellationRequested && !ct.IsCancellationRequested;

            try
            {
                var call = new ToolCall
                {
                    Profile  = profile,
                    Snapshot = snapshot,
                    Args     = arguments,
                    Now      = now,
                    TimedOut = TimedOut,
                    Gone     = ct,
                    MayQuerySpans = MayQuerySpans(profile, snapshot, Kept),
                    ReadsLogs     = ReadsLogs(profile, snapshot, Kept),
                    ReadsMetrics  = ReadsMetrics(profile, snapshot, Kept),
                };
                if (published is not null) return await tools.RunPublishedAsync(published, call, deadline.Token).ConfigureAwait(false);
                if (signal == McpSignals.Alerts)  return await alerts.RunAsync(name, call, deadline.Token).ConfigureAwait(false);
                if (signal == McpSignals.Metrics) return await metrics.RunAsync(call, deadline.Token).ConfigureAwait(false);
                if (!readsStore) return queries.Run(name, call);
                if (!readsTraces) return await tools.RunAsync(name, call, deadline.Token).ConfigureAwait(false);

                var answer = await traces.RunAsync(name, call, deadline.Token).ConfigureAwait(false);
                // A trace store that shut down while the call read answers EMPTY from then on,
                // not with an exception: an answer made of such reads would say "no trace" of a
                // trace that is there.
                return traces.Availability == QueryAvailability.Closed
                    ? ToolResult.Refused(RefusalKind.Unavailable, ClosedStore(McpSignals.Traces))
                    : answer;
            }
            catch (OperationCanceledException) when (TimedOut())
            {
                return new ToolResult
                {
                    Text    = $"The call ran out of its {gate.Budget.TotalSeconds:0} s budget before it had an answer. Narrow the time window or the filter.",
                    IsError = true,
                    Status  = ToolResult.TimedOut,
                };
            }
            catch (ObjectDisposedException) when (IsClosed(signal))
            {
                return ToolResult.Refused(RefusalKind.Unavailable, ClosedStore(signal));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // the client went away: there is nobody to answer
        }
        catch (Exception e)
        {
            // The exception can name segment paths and internals; the client gets a stable sentence.
            logger.LogError(e, "AI tool {Tool} failed for profile {Profile}", name, profile.Name);
            return new ToolResult
            {
                Text    = "The tool failed on the server. The server log has the details.",
                IsError = true,
                Status  = ToolResult.Failed,
            };
        }
        finally
        {
            limiter.Exit();
        }
    }

    /// <summary>
    /// The profile behind a request. The endpoint's policy has already required an authenticated
    /// profile key, so a request without one here means the profile was deleted between the
    /// check and this line — refused as any unknown key is.
    /// </summary>
    private static McpProfile ProfileOf(ClaimsPrincipal? user, McpSnapshot snapshot)
    {
        string? id = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        return id is not null && snapshot.FindProfile(id) is { } profile
            ? profile
            : throw new McpException("This key does not belong to an AI profile.");
    }
}

/// <summary>
/// Tells the clients that hold a session when their tool list may have changed, so a tool
/// published in Settings shows up without anyone reconnecting.
///
/// <para>Only a client that opened with <c>initialize</c> has a session to be told on. A client
/// on the 2026-07-28 revision has none: its list carries a time to live instead, and it asks
/// again when that runs out.</para>
///
/// <para>A session is held here from its <c>initialize</c> to its end, by the server the SDK runs
/// it with (<see cref="RunAsync"/>). Not by the server a request is handed: that one is the
/// request's own, and nothing keeps it once the request is answered — a registry that held the
/// first one a session's requests were handed, weakly, lost the session at the first garbage
/// collection after that request, and its client missed the changes that followed.</para>
/// </summary>
internal sealed class McpSessions
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, McpServer> _sessions =
        new(StringComparer.Ordinal);

    public McpSessions(McpStore store) => store.ToolListsChanged += NotifyAll;

    /// <summary>
    /// Runs one session, and holds it while it runs. A request of the 2026-07-28 revision is run
    /// here too, once per request, and has no session to hold.
    /// </summary>
    public async Task RunAsync(McpServer server, CancellationToken ct)
    {
        if (server.SessionId is not { } id)
        {
            await server.RunAsync(ct).ConfigureAwait(false);
            return;
        }

        _sessions[id] = server;
        try
        {
            await server.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (_sessions.TryRemove(new KeyValuePair<string, McpServer>(id, server))) Released?.Invoke(id);
        }
    }

    /// <summary>Whether the session of this id is held: for the tests.</summary>
    internal bool Holds(string sessionId) => _sessions.ContainsKey(sessionId);

    /// <summary>Raised with a session's id once it has ended and is held no more: for the tests.</summary>
    internal event Action<string>? Released;

    private void NotifyAll()
    {
        foreach (var (_, server) in _sessions) _ = NotifyAsync(server);
    }

    private static async Task NotifyAsync(McpServer server)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, limit.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The session is ending, or its client does not read what it is sent: it lists again
            // when it reconnects. It stays held until it ends, so a client slow this once is told
            // of the next change.
        }
    }
}
