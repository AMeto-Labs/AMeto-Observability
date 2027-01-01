using System.Text.Json;
using Ameto.Mcp.Masking;

namespace Ameto.Mcp.Tools;

/// <summary>A tool as it is offered: its name, what it is for, and the JSON Schema of its arguments.</summary>
public sealed record ToolDefinition(string Name, string Title, string Description, JsonElement InputSchema)
{
    /// <summary>The signal the tool reads: its store, its rules, its place in Settings.</summary>
    public required McpSignals Signal { get; init; }

    /// <summary>True for a tool that takes a filter or a query the AI writes itself.</summary>
    public bool TakesFreeFilter { get; init; }

    /// <summary>
    /// True for a tool a new profile is given when the request names no tools — the one
    /// definition both <c>McpStore.CreateProfile</c> and the client's new-profile form read. The
    /// log tools only: the tools of another signal are switched on by an admin, by name.
    /// </summary>
    public bool DefaultOn { get; init; }

    /// <summary>
    /// The group the tool stands in, in Settings: its signal's by name, or — for a tool about what is kept here for people, and
    /// not about what was logged — one of its own.
    /// </summary>
    public string Group { get => field ?? McpSignalNames.Of(Signal); init; }

    /// <summary>
    /// True for a tool that saves something for people to find. Off in every profile, a new one too, until an admin switches it
    /// on there by its name.
    /// </summary>
    public bool Writes { get; init; }
}

/// <summary>
/// The tools every installation has. Each signal's tools are a handful whose purposes do not
/// overlap, and each of them is a step of one investigation — the shape of a window, the rows,
/// the numbers, one row up close, the vocabulary: a model picks well among few.
/// </summary>
public static class BuiltInTools
{
    public const string Overview  = "logs_overview";
    public const string Search    = "logs_search";
    public const string Aggregate = "logs_aggregate";
    public const string Query     = "logs_query";
    public const string Context   = "logs_context";
    public const string Fields    = "logs_fields";

    public const string TracesOverview = "traces_overview";
    public const string TracesSearch   = "traces_search";
    public const string TracesGet      = "traces_get";
    public const string TracesFields   = "traces_fields";

    /// <summary>The group of the tools about the queries kept for people.</summary>
    public const string QueriesGroup = "queries";

    public const string QueriesList = "queries_list";
    public const string QueriesSave = "queries_save";

    public const string MetricsCatalog = "metrics_catalog";

    public const string AlertsList    = "alerts_list";
    public const string AlertsHistory = "alerts_history";
    public const string AlertsPreview = "alerts_preview";
    public const string AlertsCreate  = "alerts_create";

    /// <summary>What a rule is, in the arguments of the two tools that take one.</summary>
    private const string RuleProperties = """
        "signal": { "type": "string", "enum": ["logs", "traces", "metrics"], "description": "What the rule is over." },
        "filter": { "type": "string", "description": "Which events or spans it reads. logs: as logs_search takes it. traces: TraceQL, as traces_search takes it. Empty: all this profile reads. A token (h:…) in it is kept as the value it stands for, where a search would take the token. Not for metrics." },
        "measure": { "type": "string", "enum": ["count", "count_of", "sum", "min", "max", "avg", "error_rate", "p50", "p95", "p99", "traces"], "description": "What is compared with the threshold. logs: count (of events; default), count_of (of those that have the property), sum, min, max, avg of the property. traces: count (of spans; default), error_rate in percent, p50, p95, p99, max, avg of their durations in milliseconds, or traces, the number of traces trace_search finds." },
        "property": { "type": "string", "description": "logs: the property count_of, sum, min, max or avg is of." },
        "trace_search": { "type": "object", "description": "With measure traces: which ones, as the Traces page asks.", "properties": { "service": { "type": "string" }, "name": { "type": "string", "description": "A part of the root span's name." }, "status": { "type": "string", "enum": ["Ok", "Error", "Unset"] }, "minDurationMs": { "type": "number" }, "maxDurationMs": { "type": "number" }, "httpStatus": { "type": "string", "description": "500, or 5xx." } } },
        "metric": { "type": "string", "description": "metrics: the metric's name, as metrics_catalog lists it." },
        "aggregation": { "type": "string", "enum": ["last", "avg", "min", "max", "sum", "rate", "increase", "quantile"], "description": "metrics: how the window becomes one number. Default: last." },
        "quantile": { "type": "number", "description": "metrics: with aggregation quantile, such as 0.95." },
        "labels": { "type": "object", "additionalProperties": { "type": "string" }, "description": "metrics: only series with these labels; several values of one as a|b." },
        "group_by": { "type": "array", "items": { "type": "string" }, "description": "Split by these: properties of events, service, name or .attributes of spans, labels of a metric." },
        "per_group": { "type": "boolean", "description": "An alert for each group (default with group_by), or one for the group furthest past the threshold." },
        "comparator": { "type": "string", "enum": [">=", ">", "<", "<="], "description": "Default: >=. For 'nothing arrived': count < 1." },
        "threshold": { "type": "number", "description": "What the value is compared with." },
        "window": { "type": "string", "description": "How much time each check looks back: 5m (default), 1h." },
        "for": { "type": "string", "description": "How long it has to hold before the rule fires: 2m. Default: at once." }
        """;

    private const string TimeProperties = """
        "from": { "type": "string", "description": "Start of the window: ISO-8601, or relative such as -15m, -2h, -1d. Default: one hour before 'to'." },
        "to": { "type": "string", "description": "End of the window: ISO-8601, 'now', or relative. Default: now." }
        """;

    public static readonly IReadOnlyList<ToolDefinition> All =
    [
        new(Overview, "Log overview",
            "The shape of a time window before reading any event: how many events, by level and by service, " +
            "the most frequent message templates and the exception types that occurred. Start here.",
            Schema($$"""
                { "type": "object", "properties": {
                    {{TimeProperties}},
                    "service": { "type": "string", "description": "Only this service." }
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true },

        new(Search, "Search log events",
            "Events matching a filter, grouped by message template: the template once, then a table of the properties that differ. " +
            "Each row has a 'ref' for logs_context. Values replaced by tokens (h:…) can be filtered on by the token. " +
            "The answer is cut to a budget: when it says 'more', call again with the same arguments and the cursor it gives.",
            Schema($$"""
                { "type": "object", "properties": {
                    "filter": { "type": "string", "description": "Filter expression, e.g. @l = 'Error' and StatusCode >= 500, or plain words: they are looked for in the message template and the exception, not in property values. Empty: every event." },
                    {{TimeProperties}},
                    "service": { "type": "string", "description": "Only this service." },
                    "levels": { "type": "array", "items": { "type": "string", "enum": ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"] }, "description": "Only these levels." },
                    "fields": { "type": "array", "items": { "type": "string" }, "description": "Only these properties in the answer. Default: all of them." },
                    "limit": { "type": "integer", "minimum": 1, "description": "Most events to return. Default 50." },
                    "order": { "type": "string", "enum": ["newest", "oldest"], "description": "Default: newest first." },
                    "cursor": { "type": "string", "description": "The cursor from the previous answer, to continue after it. An end of the window not passed is the one the cursor was handed on in; from and to passed with it are taken relative to when the search began, so the same ones read the same window. The other arguments are those of the call that handed it on: with another filter, service, levels or order it is refused." }
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true, TakesFreeFilter = true },

        new(Aggregate, "Count and group log events",
            "Answers with a table instead of events: select count(*) where @l = 'Error' group by @service. " +
            "Aggregates: count(*), count(P), sum(P), min(P), max(P), avg(P). Clauses: where <filter>, group by <property>[, …], limit <n>. " +
            "sum, min, max and avg are made of measurements: a number kept as text is not counted, nor is a number an answer would hide " +
            "(the answer says how many values were left out), and a hidden property can only be counted. " +
            "Rows come largest first. A partial answer says so: its numbers are then floors, not totals.",
            Schema($$"""
                { "type": "object", "required": ["query"], "properties": {
                    "query": { "type": "string", "description": "The select query." },
                    {{TimeProperties}}
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true, TakesFreeFilter = true },

        new(Query, "Query log events as a table",
            "Answers with a table of what you select, in two forms. Fields of events: select @t, @service, StatusCode, fromJson(Body).order.id as orderId " +
            "from events where @l = 'Error' order by StatusCode desc limit 20. " +
            "Or one row per group, with values picked from its events: select @tr, first(RequestBody where has(RequestUrl)) as request, max(Elapsed) as ms, count(*) " +
            "from events where @tr in (select @tr where ['1'].ServiceId = 9) group by @tr — every event of the traces that have such an event, a row for each trace. " +
            "Picks: first(P), last(P) by time, list(P), beside count, sum, min, max, avg and the percentiles p50, p90, p95 and p99 (to about 1 %); " +
            "each may say of which events: count(where @l = 'Error'). " +
            "Use it for one value out of a JSON or XML body, for several values of one trace side by side, and for events found by other events; " +
            "to read events as they are, logs_search is shorter.",
            Schema($$"""
                { "type": "object", "required": ["query"], "properties": {
                    "query": { "type": "string", "description": "select <fields or picks> from events [where <filter>] [group by <fields>] [order by <column> [desc]] [limit <n>]. Name the fields: select * is not available." },
                    {{TimeProperties}}
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true, TakesFreeFilter = true },

        new(Context, "One event and what surrounds it",
            "One event in full — every property, the whole exception with its stack trace — and the events of the same service " +
            "just before and after it, plus the events of the same trace when it has one. Takes the 'ref' of a row from logs_search.",
            Schema("""
                { "type": "object", "required": ["ref"], "properties": {
                    "ref": { "type": "string", "description": "The event's ref, exactly as a logs_search row gave it." },
                    "before": { "type": "integer", "minimum": 0, "description": "Events of the same service before it. Default 5." },
                    "after": { "type": "integer", "minimum": 0, "description": "Events of the same service after it. Default 5." },
                    "trace": { "type": "boolean", "description": "Also list the events of the same trace. Default true." }
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true },

        new(Fields, "Properties a service logs",
            "The properties found in recent events, each with how often it occurs, its type, sample values, and whether it is hidden " +
            "(a hidden property can only be tested with = in a filter). Ends with a short reference of the filter syntax.",
            Schema($$"""
                { "type": "object", "properties": {
                    "service": { "type": "string", "description": "Only this service." },
                    {{TimeProperties}}
                } }
                """))
            { Signal = McpSignals.Logs, DefaultOn = true },

        new(TracesOverview, "Trace overview",
            "The shape of a time window before reading any trace: per service, spans, errors, the error rate and the p50, p95 and p99 " +
            "of span durations; the calls between services, with their errors and p95. Start here.",
            Schema($$"""
                { "type": "object", "properties": {
                    {{TimeProperties}},
                    "service": { "type": "string", "description": "Only this service." }
                } }
                """))
            { Signal = McpSignals.Traces },

        new(TracesSearch, "Search traces",
            "Traces with at least one span matching a TraceQL filter, newest first. Each trace is one row, made of all its spans in the window " +
            "that match, as its read by id returned them (a note names a row whose read is known to have left out a span the search met): " +
            "its 'ref' for traces_get, the start, service, name and duration of its root span (or of its earliest matching span " +
            "when the root does not match), its status, how many spans matched, and their services. " +
            "Filter examples: { status = error }, { .http.route = \"/pay\" && duration > 500ms }, { service = \"api\" && name = \"GET /users\" }. " +
            "Values replaced by tokens (h:…) can be filtered on by the token with = or !=. " +
            "The answer is cut to a budget: when it says 'more', call again with the same arguments and the cursor it gives.",
            Schema($$"""
                { "type": "object", "properties": {
                    "filter": { "type": "string", "description": "A TraceQL span filter in braces, e.g. { status = error && .db.system = \"postgresql\" }. Empty: every span." },
                    {{TimeProperties}},
                    "service": { "type": "string", "description": "Only spans of this service." },
                    "limit": { "type": "integer", "minimum": 1, "description": "Most traces to return. Default 20." },
                    "cursor": { "type": "string", "description": "The cursor from the previous answer, to continue after it, with the same filter and service. An end of the window not passed is the one the cursor was handed on in; from and to passed with it are taken relative to when the search began, so the same ones read the same window." }
                } }
                """))
            { Signal = McpSignals.Traces, TakesFreeFilter = true },

        new(TracesGet, "One trace as a tree of spans",
            "The spans of one trace as a tree: offset from the trace's start, duration, service, kind, name, status and span id, " +
            "indented by depth. Attributes are shown for the root, for the spans with an error and then as the budget allows. " +
            "Takes the 'ref' of a traces_search row, or a trace id from a log event's @tr; 'span' shows one span with every attribute.",
            Schema("""
                { "type": "object", "required": ["trace"], "properties": {
                    "trace": { "type": "string", "description": "The trace id: 32 hex digits, as a traces_search row or a log event's @tr gave it." },
                    "span": { "type": "string", "description": "One span of the trace, by its id (16 hex digits): that span with every attribute." },
                    "attributes": { "type": "string", "enum": ["auto", "all", "none"], "description": "auto: the root's, the failed spans' and then as the budget allows. Default auto." }
                } }
                """))
            { Signal = McpSignals.Traces },

        new(TracesFields, "Attributes spans carry",
            "The attribute keys found in recent spans, each with how often it occurs, its type, sample values, and whether it is hidden " +
            "(a hidden attribute can only be tested with = or != in a filter). Ends with a short reference of the TraceQL syntax.",
            Schema($$"""
                { "type": "object", "properties": {
                    "service": { "type": "string", "description": "Only this service." },
                    {{TimeProperties}}
                } }
                """))
            { Signal = McpSignals.Traces },

        new(MetricsCatalog, "Metrics and their labels",
            "The names of the metrics, with the kind and the unit of each; with 'metric', the labels of that one and their values. " +
            "No values of the metrics themselves: this tool is for writing an alert rule over one (alerts_create).",
            Schema("""
                { "type": "object", "properties": {
                    "search": { "type": "string", "description": "Only metrics with this in their name." },
                    "metric": { "type": "string", "description": "One metric by its name: its labels." }
                } }
                """))
            { Signal = McpSignals.Metrics },

        new(QueriesList, "The queries this profile has saved",
            $"The queries this profile has saved for the people who use Ameto ({QueriesSave}): each with its name, when it was saved and its text. " +
            $"A token (h:…) it was saved with is that token again; any other value this profile may not read stands as {FilterMask.Hidden}, which is not the value: " +
            "to save the query anew, write the value or its token there. Look here before saving one, so as not to keep the same query twice.",
            Schema("""{ "type": "object", "properties": {} }"""))
            { Signal = McpSignals.Logs, Group = QueriesGroup },

        new(QueriesSave, "Save a query for people",
            "Keeps a query under a name for the people who use Ameto: they find it on the Query page, in the list \"From AI\", open it and run it. " +
            "Only when the person you work for asks to keep a query, or agrees to it — not for the steps of your own work. " +
            "Run the query first and save the one that worked. A name this profile has used before replaces that query. Nobody is notified.",
            Schema("""
                { "type": "object", "required": ["name", "query"], "properties": {
                    "name": { "type": "string", "maxLength": 120, "description": "What people will see in the list: a few words in their language that say what the query answers, e.g. Slow payments by merchant." },
                    "query": { "type": "string", "description": "A whole query, as logs_query takes it: select <fields or picks> from events [where <filter>] [group by <fields>] [order by <column> [desc]] [limit <n>]. It names no time: whoever opens it picks the window. A token (h:…) in it is kept as the value it stands for, where a search would take the token." }
                } }
                """))
            { Signal = McpSignals.Logs, Group = QueriesGroup, TakesFreeFilter = true, Writes = true },

        new(AlertsList, "Alert rules and what fires now",
            "The alert rules over what this profile reads: what each watches, its threshold, its value at the last check, the groups that fire, the silences " +
            "and the kinds of channels it is sent by; then the drafts of this profile that wait for an admin. " +
            $"A value this profile may not read stands as {FilterMask.Hidden}, which is not the value: to write a draft anew, write the value or its token there. " +
            "Look here before proposing a rule, so as not to propose one there is.",
            Schema("""
                { "type": "object", "properties": {
                    "firing": { "type": "boolean", "description": "Only the rules that fire now." },
                    "rule": { "type": "string", "description": "One rule by its id, with up to 50 of its groups." }
                } }
                """))
            { Signal = McpSignals.Alerts },

        new(AlertsHistory, "When alerts fired",
            "When the alert rules over what this profile reads fired and were resolved, newest first, with the value they fired at.",
            Schema($$"""
                { "type": "object", "properties": {
                    "from": { "type": "string", "description": "Start of the window: ISO-8601, or relative such as -2h, -1d. Default: one day before 'to'." },
                    "to": { "type": "string", "description": "End of the window: ISO-8601, 'now', or relative. Default: now." },
                    "rule": { "type": "string", "description": "Only this rule, by its id." },
                    "limit": { "type": "integer", "minimum": 1, "description": "Most entries to return. Default 50." }
                } }
                """))
            { Signal = McpSignals.Alerts },

        new(AlertsPreview, "Try an alert rule out",
            "What a rule would say now and, with 'range', when it would have fired, without saving anything. Use it to find a threshold that fires when something is wrong " +
            "and is quiet when it is not.",
            Schema($$"""
                { "type": "object", "required": ["signal", "threshold"], "properties": {
                    {{RuleProperties}},
                    "range": { "type": "string", "description": "Try it over this much of the past too: 6h, 1d, at most 7d and what this profile reads at once." }
                } }
                """))
            { Signal = McpSignals.Alerts, TakesFreeFilter = true },

        new(AlertsCreate, "Propose an alert rule",
            "Saves a draft of an alert rule. An admin sees it on the Alerts page with your reason, chooses where it is sent and approves or rejects it; until then it is not checked and nobody is notified. " +
            "Only when the person you work for asks for an alert, or agrees to one. Try the rule with alerts_preview first. To change a draft that still waits, pass its id as 'draft'; a rule that has been approved is the admins'.",
            Schema($$"""
                { "type": "object", "required": ["name", "why", "signal", "threshold"], "properties": {
                    "name": { "type": "string", "maxLength": 120, "description": "What people will see when it fires: a few words in their language, e.g. Payments fail at one merchant." },
                    "why": { "type": "string", "maxLength": 500, "description": "For the admin: what the rule is for and where the threshold comes from, in a sentence or two." },
                    {{RuleProperties}},
                    "severity": { "type": "string", "enum": ["info", "warning", "critical"], "description": "Default: warning." },
                    "draft": { "type": "string", "description": "The id of a draft of this profile that still waits, to write it anew." }
                } }
                """))
            { Signal = McpSignals.Alerts, TakesFreeFilter = true, Writes = true },
    ];

    /// <summary>
    /// <see cref="Query"/> as a profile is offered it that has <see cref="TracesSearch"/> too: there it reads spans beside the
    /// events. The same tool under the same name; only what is said of it is more.
    /// </summary>
    public static readonly ToolDefinition QueryOfSpans = Find(Query)! with
    {
        Title       = "Query log events and spans as a table",
        Description = Find(Query)!.Description +
            " Reads spans as well: from spans, or from events, spans for one table of both, by time. A span has @t, @tr, @sp, @service, @name, " +
            "@duration (in milliseconds), @status (Ok, Error, Unset), @kind (Server, Client, …), @parent (only for a profile that sees every service) " +
            "and its attributes under their own names: select @tr, @name, http.route, @duration from spans where @service = 'api' and @duration > 500 " +
            "order by @duration desc limit 20. A subquery may read the other source: select @t, @service, @mt from events where @tr in " +
            "(select @tr from spans where @status = 'Error'). In a table of both a value is hidden by the rules for its own row, so one that spans hide and events show is two groups.",
        InputSchema = Schema($$"""
            { "type": "object", "required": ["query"], "properties": {
                "query": { "type": "string", "description": "select <fields or picks> from events | spans | events, spans [where <filter>] [group by <fields>] [order by <column> [desc]] [limit <n>]. Name the fields: select * is not available." },
                {{TimeProperties}}
            } }
            """),
    };

    /// <summary>What a client is told about the server as a whole, once, before it uses any tool.</summary>
    public const string Instructions =
        """
        Ameto log tools. Events are structured: a message template (@mt) with {placeholders}, a level (@l: Verbose, Debug, Information, Warning, Error, Fatal), a service (@service), a timestamp (@t) and properties. Messages are not rendered: read the template next to the property columns.

        Workflow: logs_overview for the shape of a time window, logs_search to read events, logs_aggregate to count and group, logs_query for a table of chosen fields, of values inside JSON and XML bodies and of one row per trace, logs_context for one event in full and what happened around it, logs_fields for the properties a service logs.

        Time: 'from' and 'to' take ISO-8601 or relative values (-15m, -2h, -1d, now). The default window is the last hour. All times are UTC.

        Filters use Seq syntax: @l = 'Error', StatusCode >= 500, @service in ['a', 'b'], has(UserId), @mt like '%timeout%', ci_contains(@x.message, 'refused'), Request.Path = '/pay', combined with and / or / not and parentheses. Plain words are looked for in the message template and in the exception, not in property values: to search a property, name it. A property whose name is not a plain word is named in brackets: ['1'].ServiceId = 9.

        Documents: a property that holds JSON or XML as text can be asked about inside: fromJson(Body).order.id = 5, fromXml(Body, '/Reply/Code') = 'E42'.

        Hidden values: some values are replaced by tokens such as h:91c0e2aa5d17. One value has the same token wherever it is hidden the same way, so tokens can be compared, counted and grouped. To find other events with that value, filter with the token itself: UserId = 'h:91c0e2aa5d17'. A token may only stand as the value in =, != or in, and only with a property that hides the value wherever it is read: one logs_fields marks "= only", or — for a card number, an IIN or an email address a detector hid — the unmarked property it was found in. With a field that shows its values (a built-in field such as @service, a property kept as stored) it would find the value in the open, and is refused. A hidden property can only be tested with =, !=, in or has(). Do not try to work out the value behind a token.

        Answers are cut to a budget. When one ends with 'more', call again with the same arguments and the cursor it gives.
        """;

    /// <summary>The filter reference <c>logs_fields</c> ends with.</summary>
    public const string FilterReference =
        """
        filter syntax
          compare      @l = 'Error'   StatusCode >= 500   Elapsed > 2000   Name != 'x'
          lists        @l in ['Error', 'Fatal']   StatusCode not in [200, 204]
          presence     has(UserId)   not has(UserId)   has(@x) (the event carries an exception)
          text         @mt like '%timed out%'   ci_contains(@x.message, 'refused')   startsWith(Path, '/api')
          nested       Request.User.Id = 42   Headers['X-Forwarded-For'] = '10.0.0.1'
          elements     Items[0].Sku = 'A-1' (the first)   Items[%].Sku = 'A-1' (any item)   Items[%].Sku != 'A-1' (an item with another Sku or without one; never with no items)
                       not (Items[%].Sku = 'A-1')   Items[%].Sku not in ['A-1']   Items[%].Sku not like 'A-%'   (no item: these match with no items too)
                       each condition finds its own item: Items[%].Sku = 'A-1' and Items[%].Qty > 1 can match on two different items
          logic        and  or  not  ( )
          names        ['1'].ServiceId   @Properties['1'].ServiceId   Request['content-type']   (brackets for a name that is not a plain word)
          documents    fromJson(Body).order.id = 5   fromJson(Body).items[0].sku in ['A-1']   has(fromJson(Body).error)   (JSON kept as text)
                       fromXml(Body, '/Reply/Code') = 'E42'   fromXml(Body, '//*[local-name()=''Code'']') = 'E42'   (XML; a plain way down, or a name anywhere)
          built-in     @t  @l  @mt  @service  @tr  @sp  @x.type  @x.message  @x.stack
          functions    has() isDefined() startsWith() contains() endsWith() and their ci_ forms, length(), regexMatch(); no others here
          free text    plain words are looked for in the message template and the exception, not in property values; every word must appear
          hidden       a property marked "= only" takes =, !=, in and has(); so does "= only, no token", shown as stored in some services, but not with a token
          tokens       a token (h:…) stands only as the value in =, != or in: with a property marked "= only", or for a card number, IIN or email the unmarked one it was in
          aggregation  select count(*) where @l = 'Error' group by @service limit 20   (logs_aggregate)
          table        select @t, UserId, fromJson(Body).order.id as orderId from events where @l = 'Error' order by @t limit 20   (logs_query)
          per group    select @tr, first(Body where has(Url)) as request, list(@service), p95(Elapsed) from events group by @tr   (logs_query)
          subquery     @tr in (select @tr where ['1'].ServiceId = 9)   (only in logs_query: every event of the traces that have one like this)
          missing      UserId = null   UserId != null   (in logs_query also: UserId is null, UserId is not null)
          strings are in single quotes; a quote inside one is doubled: 'can''t'
        """;

    /// <summary>What a client is told about the trace tools, after <see cref="Instructions"/>, when it is offered one of them.</summary>
    public const string TraceInstructions =
        """
        Ameto trace tools. A trace is the spans of one request across services. A span has a service, a name, a kind (server, client, producer, consumer, internal), a start, a duration, a status (ok, error, unset) and attributes such as http.route or db.system.

        Workflow: traces_overview for the services, their latency and errors and the calls between them; traces_search to find traces with a TraceQL filter; traces_get for one trace as a tree of spans; traces_fields for the attributes spans carry. A log event's @tr is a trace id traces_get takes.

        Filters use TraceQL in braces, and one span must meet the whole filter: { status = error }, { .http.route = "/pay" && duration > 500ms }, { service = "checkout" && .http.response.status_code >= 500 }, { kind = server && .db.system != nil }. An attribute is written with a leading dot and no span. or resource. prefix; strings are in double quotes, where a backslash begins an escape (\\ is one backslash), or in backticks, where it stands for itself, and compared ignoring case. =~ and !~ take a regular expression that must match the whole value, also ignoring case: { name =~ "GET /orders/.*" }; there is no other substring match.

        Hidden values: a hidden attribute or span name shows a token such as h:91c0e2aa5d17; one value has the same token wherever it is hidden the same way, in logs too. To find spans with that value, the token stands, in quotes, as the value of = or != — only with an attribute that hides the value wherever it is read: one traces_fields marks "= only", or — for a card number, an IIN or an email address a detector hid — the unmarked attribute it was found in. Example: { .user.id = "h:91c0e2aa5d17" }. A hidden attribute takes = and != only: no order, no pattern. Do not try to work out the value behind a token.

        Answers are cut to a budget. When traces_search ends with 'more', call again with the same arguments and the cursor it gives.
        """;

    /// <summary>What a client is told, after the two above, when it is offered <see cref="QueryOfSpans"/>.</summary>
    public const string SpanQueryInstructions =
        """
        logs_query reads spans too: from spans, or from events, spans for one table of both. A query is written in the syntax of the log filters, not in TraceQL: @status = 'Error', @duration > 500 (milliseconds), http.route = '/pay' — an attribute by its name, without a leading dot, and strings in single quotes. Plain words are looked for in the name of a span. Use it for spans side by side, percentiles (p95(@duration)) and the log events of traces found by their spans; traces_get for one trace as a tree.
        """;

    /// <summary>The filter reference <c>traces_fields</c> ends with.</summary>
    public const string TraceQLReference =
        """
        TraceQL syntax (traces_search)
          braces       { ... } around the filter; one span must meet all of it, and its trace is the result
          attributes   .http.route = "/pay"   .http.response.status_code >= 500   .retry.count > 2   (a leading dot; no span. or resource. prefix)
          intrinsics   duration > 500ms   status = error   service = "checkout"   name = "GET /pay"   kind = server
          compare      =  !=  >  >=  <  <=   (status and kind take = and != only)
          patterns     name =~ "GET /orders/.*"   .db.statement !~ "select .*"   (a regular expression on the whole value, ignoring case, on a name, a service or an attribute; a quoted string with none of \.*+?|()[]{}^$ is compared as = and != compare)
          logic        &&  ||  !( )
          presence     .tenant = nil (absent)   .tenant != nil (present)
          roots        nestedSetParent < 0 (a trace's root span)   nestedSetParent >= 0 (any other); only for a profile that sees every service
          values       strings "in double quotes", where a backslash begins an escape (\" \\ \n), or `in backticks`, where it stands for itself, as for a pattern: `/orders/\d+`; compared ignoring case; numbers 42, 1.5, -3; durations 150us, 200ms, 1.5s, 2m, 1h
          status       error  ok  unset            kind   server  client  producer  consumer  internal  unspecified
          hidden       an attribute marked "= only" takes = and !=, no order and no pattern; so does "= only, no token", shown as stored in some services, but not with a token
          tokens       a token (h:…) stands only, in quotes, as the value of = or != with an attribute marked "= only", or the span name when it is hidden; never in a pattern
          too slow     a pattern that runs too long stops the search, and the answer names it: write it without a counted repetition after .* or inside another one
        """;

    /// <summary>What a client is told, after the above, when it is offered <see cref="QueriesSave"/>.</summary>
    public const string SaveQueryInstructions =
        """
        Saving: queries_save keeps a query for people, by name, on the Query page of Ameto. Save one when the person asks for it or agrees to it, after running it, and tell them the name you gave it. What you save, and every call, is recorded under this profile's name.
        """;

    /// <summary>What a client is told when it is offered a tool about the alerts.</summary>
    public const string AlertInstructions =
        """
        Alerts: start with alerts_list (firing: true for what is wrong now), then look at the data behind a rule with the filter it has. alerts_history says when it fired before.
        """;

    /// <summary>What a client is told, after that, when it is offered <see cref="AlertsCreate"/>.</summary>
    public const string ProposeAlertInstructions =
        """
        Proposing a rule: find the filter with a search, try the rule with alerts_preview and a range, and save it with alerts_create when the person asks for it or agrees to it. It is a draft: say that an admin has to approve it on the Alerts page and choose where it is sent.
        """;

    /// <summary>
    /// The server's instructions for a profile offered tools of <paramref name="offered"/>: the
    /// part of each signal it has a tool of, and no word of one it has none of.
    /// </summary>
    /// <param name="spanQueries">Whether it is offered <see cref="QueryOfSpans"/>.</param>
    /// <param name="savesQueries">Whether it is offered <see cref="QueriesSave"/>.</param>
    /// <param name="alerts">Whether it is offered a tool about the alerts.</param>
    /// <param name="proposes">Whether it is offered <see cref="AlertsCreate"/>.</param>
    public static string InstructionsFor(
        McpSignals offered, bool spanQueries = false, bool savesQueries = false, bool alerts = false, bool proposes = false)
    {
        bool logs = (offered & McpSignals.Logs) != 0, traces = (offered & McpSignals.Traces) != 0;
        var parts = new List<string>(5);
        // Those of the logs also where no signal is read: they say what a token is.
        if (logs || !traces)               parts.Add(Instructions);
        if (traces)                        parts.Add(TraceInstructions);
        if (logs && traces && spanQueries) parts.Add(SpanQueryInstructions);
        if (savesQueries)                  parts.Add(SaveQueryInstructions);
        if (alerts)                        parts.Add(AlertInstructions);
        if (proposes)                      parts.Add(ProposeAlertInstructions);
        return string.Join("\n\n", parts);
    }

    /// <summary>Whether a tool a profile is offered is built in, in either wording, and not a published one that stands in the place of a built-in by its name.</summary>
    public static bool Holds(ToolDefinition tool) => ReferenceEquals(tool, QueryOfSpans) || ReferenceEquals(tool, Find(tool.Name));

    public static ToolDefinition? Find(string name)
    {
        foreach (var tool in All)
            if (tool.Name.Equals(name, StringComparison.Ordinal)) return tool;
        return null;
    }

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
