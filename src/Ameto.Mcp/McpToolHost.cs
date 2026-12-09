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
    McpStore store, LogTools tools, McpAudit audit, McpCallLimiter limiter, ISearchGate gate,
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
    /// on for the profile, and not one the profile's own settings withdraw.
    /// </summary>
    internal static bool OffersBuiltIn(McpProfile profile, ToolDefinition tool, McpSettings settings) =>
        profile.ToolsMode != McpToolsMode.PublishedOnly
        && (!tool.TakesFreeFilter || profile.FreeFilters)
        && profile.Tools.Contains(tool.Name, StringComparer.Ordinal)
        && !settings.DisabledTools.Contains(tool.Name, StringComparer.Ordinal);

    /// <summary>
    /// The tools a profile is offered, in the order they are listed: the built-in ones it has
    /// switched on, then the published ones it was granted. Built from the database rows as they
    /// are at this moment — which is all there is to a tool being "created dynamically".
    /// </summary>
    internal static IEnumerable<ToolDefinition> Offered(McpProfile profile, McpSnapshot snapshot)
    {
        foreach (var tool in BuiltInTools.All)
            if (OffersBuiltIn(profile, tool, snapshot.Settings)) yield return tool;

        foreach (var tool in snapshot.Tools)
            if (tool.OfferedTo(profile))
                yield return new ToolDefinition(tool.Name, tool.Name, tool.Description, PublishedToolBinder.InputSchema(tool));
    }

    public ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct)
    {
        var snapshot = store.Current;
        var profile  = ProfileOf(request.User, snapshot);
        var list = new List<Tool>();
        foreach (var definition in Offered(profile, snapshot))
            list.Add(new Tool
            {
                Name        = definition.Name,
                Title       = definition.Title,
                Description = definition.Description,
                InputSchema = definition.InputSchema,
                Annotations = new ToolAnnotations { Title = definition.Title, ReadOnlyHint = true, OpenWorldHint = false },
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

        // A name is a built-in tool the profile has switched on, or a published one it was granted.
        var builtIn   = BuiltInTools.Find(name);
        var published = builtIn is null ? snapshot.FindTool(name) : null;
        bool offered  = builtIn is not null
            ? OffersBuiltIn(profile, builtIn, snapshot.Settings)
            : published?.OfferedTo(profile) == true;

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
        else if (storage.Availability == QueryAvailability.Closed)
            result = ToolResult.Refused(RefusalKind.Unavailable, "The log store has shut down. Logs are available again once the server has restarted.");
        else
            result = await RunAsync(name, published, profile, snapshot, arguments, now, ct).ConfigureAwait(false);

        if (McpAudit.Keeps(repeats))
            audit.Record(profile, Shown(name),
                argumentsLength > McpAudit.MaxArgumentChars ? $"(not kept: {argumentsLength} characters)" : ArgumentsJson(arguments),
                result, Stopwatch.GetElapsedTime(started), ClientOf(request.Server), repeats, now);
        store.Touch(profile.Id, now);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = result.Text }],
            IsError = result.IsError,
        };
    }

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

    private async Task<ToolResult> RunAsync(
        string name, McpPublishedTool? published, McpProfile profile, McpSnapshot snapshot,
        Dictionary<string, JsonElement> arguments, DateTimeOffset now, CancellationToken ct)
    {
        if (!await limiter.TryEnterAsync(snapshot.Settings.MaxConcurrent, PlaceWait, ct).ConfigureAwait(false))
            return ToolResult.Refused(RefusalKind.Limit, "The server is running as many AI searches as it allows. Try again in a moment.");
        try
        {
            using var slot = await gate.TryEnterAsync(ct).ConfigureAwait(false);
            if (slot is null) return ToolResult.Refused(RefusalKind.Limit, "Too many searches are running on the server. Try again in a moment.");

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
                };
                return published is null
                    ? await tools.RunAsync(name, call, deadline.Token).ConfigureAwait(false)
                    : await tools.RunPublishedAsync(published, call, deadline.Token).ConfigureAwait(false);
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
            catch (ObjectDisposedException) when (storage.Availability == QueryAvailability.Closed)
            {
                return ToolResult.Refused(RefusalKind.Unavailable, "The log store has shut down. Logs are available again once the server has restarted.");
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
