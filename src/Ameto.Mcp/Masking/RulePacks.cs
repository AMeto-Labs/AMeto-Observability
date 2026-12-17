namespace Ameto.Mcp.Masking;

/// <summary>
/// A set of field rules an admin adds with one button. Once added they are ordinary rules — each
/// can be changed or deleted on its own — and nothing adds them by itself on an upgrade.
/// </summary>
public sealed record McpRulePack(
    string Id, string Name, string Description, MaskAction Action, McpSignals Signals, IReadOnlyList<string> Fields);

/// <summary>The packs Settings offers, for the attributes OpenTelemetry instrumentation writes.</summary>
public static class McpRulePacks
{
    public const string PersonalData = "otel-personal-data", ShownInStrict = "otel-shown-in-strict";

    /// <summary>
    /// The attributes that carry what a person or a secret is made of: query text and its
    /// parameters, full URLs and query strings, headers, the end user, addresses of clients, a
    /// process's command line. Hashed, for every signal. A new installation starts with it.
    /// </summary>
    public static readonly McpRulePack PersonalDataPack = new(
        PersonalData,
        "OpenTelemetry: personal data and secrets",
        "Hashes the attributes OpenTelemetry instrumentation fills with query text, full URLs, headers, " +
        "the end user, client addresses and command lines. For logs, traces and metrics.",
        MaskAction.Hash,
        McpSignals.All,
        [
            "db.statement", "db.query.text", "db.query.parameter.*",
            "url.full", "http.url", "url.query", "http.target",
            "http.request.header.*", "http.response.header.*", "rpc.request.metadata.*",
            "enduser.*", "user.*", "session.id",
            "client.address", "network.peer.address", "net.peer.ip", "http.client_ip",
            "user_agent.original", "http.user_agent",
            "process.command_line", "process.command_args", "process.owner",
            "graphql.document", "geo.*",
        ]);

    /// <summary>
    /// The attributes that say what kind of call a span is — method, route, status, system,
    /// operation, the host and the deployment — kept as stored, so that Strict mode is usable for
    /// traces and metrics. A keep sends the value at its own path as it is stored in BOTH modes,
    /// and the detectors leave it alone (<see cref="MaskAction.Keep"/>).
    /// </summary>
    public static readonly McpRulePack ShownInStrictPack = new(
        ShownInStrict,
        "OpenTelemetry: shown in Strict mode",
        "Keeps the attributes that say what a call is — method, route, status, the system and the operation, " +
        "the host and the deployment — as they are stored, in both modes: the detectors do not look through them. " +
        "For traces and metrics.",
        MaskAction.Keep,
        McpSignals.Traces | McpSignals.Metrics,
        [
            "http.request.method", "http.method", "http.response.status_code", "http.status_code", "http.route",
            "url.scheme", "server.address", "server.port", "network.protocol.*",
            "rpc.system", "rpc.service", "rpc.method", "rpc.grpc.status_code",
            "db.system", "db.system.name", "db.namespace", "db.name", "db.operation", "db.operation.name", "db.collection.name",
            "messaging.system", "messaging.operation", "messaging.destination.name",
            "error.type", "peer.service", "service.version", "deployment.environment*",
            "host.name", "k8s.namespace.name", "k8s.pod.name", "k8s.deployment.name", "cloud.region",
            "code.function", "code.namespace", "thread.name",
        ]);

    public static readonly IReadOnlyList<McpRulePack> All = [PersonalDataPack, ShownInStrictPack];

    public static McpRulePack? Find(string id)
    {
        foreach (var pack in All)
            if (pack.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return pack;
        return null;
    }

    /// <summary>
    /// True when <paramref name="rules"/> already hold the pack's rule for <paramref name="field"/>:
    /// the same field, the same action, every service, and at least the pack's signals. A rule
    /// that differs in any of them is the admin's own, and the pack's is added beside it.
    /// </summary>
    public static bool Holds(IReadOnlyList<McpMaskRule> rules, McpRulePack pack, string field)
    {
        foreach (var rule in rules)
            if (rule.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
                && rule.Action == pack.Action
                && rule.Services.Count == 0
                && (rule.Signals & pack.Signals) == pack.Signals)
                return true;
        return false;
    }
}
