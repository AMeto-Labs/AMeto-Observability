//! The log endpoints, the filter language and the queries.

use serde_json::json;

use super::Window;
use crate::step::{ADMIN, LOGS_ONLY, MANAGER, Step, VIEWER, What, Who, delete, get, post, q, send};

const READS: Who = Who::Key("key:read-logs");

/// Filters that are answered: every function, operator, kind of path and kind of value of `docs/FILTER_EXPRESSIONS.md`.
const FILTERS: &[&str] = &[
    // Text anywhere.
    "basket",
    "order closed",
    "чай",
    "\"Heartbeat\"",
    "ТОВАР",
    // The event's own fields.
    "@l = 'Error'",
    "@l in ['Warning', 'Fatal']",
    "Level <> 'Information' and Level != 'Debug'",
    "@l not in ['Debug', 'Verbose', 'Information']",
    "@service = 'shop-api'",
    "@service in ['billing-api', 'доставка-api']",
    "ServiceName = 'SHOP-WEB'",
    "contains(@service, 'api') and not (@service like 'shop-%')",
    "@service = null",
    "@mt = 'Heartbeat'",
    "@m like 'Request%'",
    "@mt like '%склада%'",
    "has(@x)",
    "@x.exists = false and @l = 'Error'",
    "@x.type = 'System.TimeoutException'",
    "@x.inner.type = 'System.IO.IOException'",
    "contains(@x.message, 'No answer')",
    "contains(@x.stack, 'Step3')",
    "contains(@x, 'InvalidOperation')",
    "contains(@x, 'Declined')",
    "@x = 'Shop.Payments.DeclinedException'",
    "has(@tr) and has(@sp)",
    "@t >= '2026-11-02T02:00:00Z' and @t < '2026-11-02T02:05:00Z'",
    // Numbers as they are stored and as they are written.
    "OrderId = 9007199254740993",
    "OrderId = 9007199254740992",
    "Big = 9007199254740993",
    "Big = -9223372036854775808",
    "Big = 9223372036854775807",
    "Huge > 18446744073709551600",
    "Huge > 100000000000000000000",
    "Ratio = 0.3",
    "Ratio = 0.30000000000000004",
    "Ratio >= 100000000000000000000",
    "Ratio = '1e20'",
    "Delta = 0",
    "Delta < 0.0001 and Delta > 0",
    "Delta > 1000000000",
    "Single = 0.1",
    "Single > 300000000000000000000000000000000000000",
    "Code = 2.5",
    "Code = '2.50'",
    "Code >= 1000",
    "Code = 42",
    "Flag = true",
    "Flag = 'TRUE'",
    "Flag != true",
    "Empty = ''",
    "Nothing = null",
    "has(Nothing)",
    "has(Empty)",
    // Words that fold.
    "UserName = 'alice'",
    "UserName = 'åsa'",
    "UserName = 'иван'",
    "UserName = 'STRASSE'",
    "UserName = 'STRAßE'",
    // Paths.
    "Headers['Api-Key-Id'] = 'k-2'",
    "@Properties['1'].ServiceId = 9",
    "@Properties[1].ServiceId = 9",
    "@Properties.1.ServiceId >= 9",
    "@Properties['http.request.method'] = 'GET'",
    "http.request.method = 'GET'",
    "Order.Amount > 1000 and Order.Currency = 'eur'",
    "Order.Lines[0].Sku = 'A-1'",
    "Order.Lines[%].Sku = 'A-1'",
    "Order.Lines[%].Sku in ['A-1', 'A-2']",
    "has(Order.Lines[%].Discount)",
    "startsWith(Order.Lines[%].Sku, 'A-')",
    "Tags[%] = 't1'",
    "length(Tags) >= 3",
    "Склад = 'Алматы-1' and Ячеек > 500",
    "Deep.d.c.b.a.d.c.b.a > 100",
    // Functions.
    "startsWith(Path, '/orders')",
    "ci_startsWith(Path, '/ORDERS')",
    "endsWith(Path, 'lines')",
    "ci_endsWith(Path, 'LINES')",
    "contains(Path, 'чай')",
    "ci_contains(Path, 'ЧАЙ')",
    "regexMatch(Path, '^/orders(/[0-9]+)?$')",
    "regexExtract(Path, '/orders/([0-9]+)', 1) = '17'",
    "length(Path) > 15",
    "toJson(StatusCode) = '500'",
    "fromJson(Payload).order.amount = 1.5",
    "fromJson(Payload).order.id > 600 and fromJson(Payload).kind = 'k0'",
    "fromXml(Body, '/Reply/ErrorCode') = '00'",
    "fromXml(Body, '/Reply/ErrorCode') = '02'",
    "fromXml(Body, '//Sum/@cur') = 'KZT'",
    "coalesce(UserId, PaymentId, 'none') = 'none' and @l = 'Fatal'",
    "toLower(UserName) = 'alice'",
    "toUpper(Method) = 'PUT'",
    "toNumber(Code) >= 12",
    "substring(Path, 1, 4) = 'cart'",
    "indexOf(Path, '/lines') > 0",
    "lastIndexOf(Path, '/') = 0",
    "replace(Path, '/orders', '/o') = '/o/17/lines'",
    "concat(Method, ' ', Path) = 'GET /cart'",
    "datePart(StartedAt, 'hour', 0) = 3",
    "datePart(StartedAt, 'day', 5) = 2 and datePart(StartedAt, 'minute') < 10",
    "timeOfDay(StartedAt, 0) > 18000000000",
    "toIsoString(StartedAt, 5) > '2026-11-02T08:30'",
    "timeSpan(DurationText) > 400000000",
    "totalMilliseconds(DurationTicks) >= 1100",
    "toTimeString(DurationTicks) >= '00:00:01'",
    "toHexString(StatusCode) = '0x1f4'",
    "bucket(Elapsed, 0.1) > 500",
    "offsetIn('Asia/Tokyo', StartedAt) = 324000000000",
    "offsetIn('Europe/Berlin', StartedAt) < 72000000000",
    "offsetIn('UTC', StartedAt) = 0",
    "arrived(@id) > 0 and @l = 'Fatal'",
    // Together.
    "(@l = 'Error' or @l = 'Fatal') and has(StatusCode) and StatusCode >= 500",
    "not has(UserId) and not (@l = 'Information') and Method in ['GET', 'POST']",
    "StatusCode not in [200, 201]",
    "Path not like '/o%'",
    "UserId = 7 and @service = 'shop-web'",
    // A question inside a question.
    "@tr in (select @tr where @l = 'Error')",
    "@tr in (select @tr from spans where @duration > 4500)",
    "@tr in (select @tr from events where UserId = 7)",
];

/// Filters that are refused: the words and the place of the mistake are a part of the answer.
const REFUSED: &[&str] = &[
    "toJson(Order) like '%\"Qty\":3%'",
    "contains(toJson(Order), 'Qty')",
    "toIsoString(StartedAt, 5) like '2026%'",
    "timeSpan(DurationText) > timeSpan('00:00:55')",
    "@tr in (select @tr from events where UserId = 7 limit 3)",
    "Headers.'Api-Key-Id' = 'k-2'",
    "Ratio >= 1e20",
    "@l = 'Error' Region = 'eu'",
    "Level =",
    "@l in [Error, Fatal]",
    "sum(Elapsed) > 5",
    "'a' != 'b'",
    "(a = 1",
    "a = 'unclosed",
    "regexMatch(Path, '(')",
    "@tr in (select @mt, @l)",
    "select count(*)",
    "a = 1 and",
    "цена == 5",
];

/// Queries of the Query page.
const QUERIES: &[&str] = &[
    "select @t, @service, Elapsed from events where has(Elapsed) order by Elapsed desc limit 20",
    "select * from events where Склад = 'Алматы-1' limit 5",
    "from events where UserId = 7 limit 4",
    "select @l, count(*) from events group by @l",
    "select count(*)",
    "select count(*) as events, avg(Elapsed), min(Elapsed), max(Elapsed), sum(Elapsed), count(Elapsed) group by @service limit 20",
    "select p50(Elapsed), p95(Elapsed), p99(Elapsed) from events",
    "select count(*) where @l = 'Error' group by @service as service, @l as level",
    "select StatusCode, count(*) as n from events group by StatusCode order by n desc limit 3",
    "select UserId, count(*) from events where has(UserId) group by UserId order by UserId limit 10",
    "select fromJson(Payload).order.amount as amount, fromXml(Body, '/Reply/ErrorCode') as code from events where has(Payload) or has(Body) limit 12",
    "select @tr, first(Target) as target, last(@mt) as last, list(@l) as levels, count(*) as n from events where has(@tr) group by @tr order by n desc limit 8",
    "select @tr, first(Target where Elapsed > 100) as slow, max(Elapsed) as ms from events where @tr in (select @tr where @l = 'Error') group by @tr limit 10",
    "select Ratio, Delta, Big, Huge, Single, Code from events where has(Ratio) limit 12",
    "select Order, Tags, Deep, Headers from events where has(Order) or has(Deep) limit 6",
    "select @service, @name, @duration, http.route from spans where @status = 'Error' and @duration > 50 order by @duration desc limit 20",
    "select @service, @name, count(*) as calls, p95(@duration) as p95, count(where @status = 'Error') as errors from spans group by @service, @name order by p95 desc",
    "select @kind, @parent, @sp, @tr, @t from spans where @parent = null order by @t limit 7",
    "from spans where @duration > 4500 limit 5",
    "select @tr, max(@duration) as ms, count(where @l = 'Error') as errors from events, spans where @tr in (select @tr from spans where @duration > 4500) group by @tr order by ms desc limit 10",
    "from spans where @tr in (select @tr from events where @l = 'Fatal') limit 6",
    "select * from events where @l = 'Nothing'",
    // Refused.
    "select",
    "select a b c",
    "select count( from events",
    "from nowhere",
    "select * from events group by @l",
    "select sum(*) from events",
    "select @t from events order by limit 5",
];

const AGGREGATES: &[&str] = &[
    "select count(*)",
    "select count(*) where @l = 'Error' group by @service",
    "select avg(Elapsed), max(Elapsed), min(Elapsed), sum(Elapsed), count(Elapsed) group by @l limit 20",
    "select count(*) group by @service as service, @l as level",
    "select count(*) group by StatusCode limit 2",
    "select count(*) group by UserName",
    "select count(*) where has(Nothing) group by Nothing",
    "select count(*) where",
    "@l = 'Error'",
];

fn named(kind: &str, text: &str) -> String {
    format!("{kind}: {text}")
}

pub fn reading(w: &Window) -> Vec<Step> {
    let mut all = Vec::new();
    let events = |query: &[(&str, &str)]| {
        let mut whole = vec![("from", w.from.as_str()), ("to", w.to.as_str())];
        whole.extend(query);
        q("/api/events", &whole)
    };
    for filter in FILTERS {
        all.push(get(named("filter", filter), ADMIN, events(&[("filter", filter), ("count", "12")])));
    }
    for filter in REFUSED {
        all.push(get(named("refused filter", filter), ADMIN, events(&[("filter", filter)])));
        all.push(get(named("validate refused", filter), LOGS_ONLY, q("/api/events/validate", &[("filter", filter)])));
    }

    // Pages, orders, windows.
    all.extend([
        get("events: the newest", VIEWER, events(&[("count", "40")])).take("id:event", "/3/id").take("t:event", "/3/@t"),
        get("events: the oldest", READS, events(&[("count", "40"), ("dir", "forward")])),
        get(
            "events: all of a quarter of an hour",
            LOGS_ONLY,
            q("/api/events", &[("from", &w.part_from), ("to", &w.part_to), ("count", "500")]),
        ),
        get(
            "events: the last hour, out of the write-ahead log",
            ADMIN,
            q("/api/events", &[("from", &w.last_from), ("to", &w.to), ("count", "1000")]),
        ),
        get("events: by levels", ADMIN, events(&[("levels", "Error,Fatal"), ("count", "15")])),
        get("events: by levels nobody knows", ADMIN, events(&[("levels", "Loud"), ("count", "3")])),
        get(
            "events: a window of another offset",
            ADMIN,
            q("/api/events", &[("from", "2026-11-02T07:00:00+05:00"), ("to", "2026-11-02T07:03:00+05:00")]),
        ),
        get(
            "events: an empty window",
            ADMIN,
            q("/api/events", &[("from", "2020-01-01T00:00:00Z"), ("to", "2020-01-02T00:00:00Z")]),
        ),
        get("events: from after to", ADMIN, q("/api/events", &[("from", &w.to), ("to", &w.from)])),
        get("events: a time that is none", ADMIN, q("/api/events", &[("from", "yesterday")])),
        get("events: a count that is none", ADMIN, events(&[("count", "many")])),
        get("events: a count of nothing", ADMIN, events(&[("count", "0")])),
        get("events: compressed", ADMIN, events(&[("count", "5")])).header("Accept-Encoding", "gzip"),
        get("events: a page to go on from", ADMIN, events(&[("count", "7"), ("filter", "@l = 'Information'")]))
            .take("id:page", "/6/id")
            .take("t:page", "/6/@t")
            .take("ticks:page", "/6/@t"),
        get(
            "events: the next page",
            ADMIN,
            events(&[("count", "7"), ("filter", "@l = 'Information'"), ("afterId", "«id:page»"), ("afterTs", "«ticks:page»")]),
        ),
        get(
            "events: the page before",
            ADMIN,
            events(&[("count", "4"), ("dir", "forward"), ("afterId", "«id:page»"), ("afterTs", "«ticks:page»")]),
        ),
        get("event: by its id", ADMIN, q("/api/events/«id:event»", &[("t", "«t:event»")])),
        get("event: without its time", ADMIN, "/api/events/«id:event»"),
        get("event: of another time", ADMIN, q("/api/events/«id:event»", &[("t", "2026-11-02T00:00:00Z")])),
        get("event: an id that is none", ADMIN, q("/api/events/abc", &[("t", "«t:event»")])),
    ]);
    for format in ["json", "jsonl", "csv", "xlsx"] {
        let body = json!({ "events": [ { "id": "«id:event»", "t": "«t:event»" }, { "id": "«id:page»", "t": "«t:page»" }, { "id": "5", "t": "«t:page»" } ], "format": format });
        all.push(post(format!("export: {format}"), VIEWER, "/api/events/export", &body));
    }
    all.extend([
        post("export: nothing", VIEWER, "/api/events/export", &json!({ "events": [] })),
        post(
            "export: none that is there",
            VIEWER,
            "/api/events/export",
            &json!({ "events": [ { "id": "5", "t": "2026-11-02T00:00:00Z" } ] }),
        ),
    ]);

    // Counts and lists of names.
    for (name, query) in [
        ("an hour a bar", vec![("bucket", "3600")]),
        ("a quarter of an hour a bar, one service", vec![("bucket", "900"), ("service", "shop-web"), ("limit", "10")]),
        ("seven minutes a bar", vec![("bucket", "420")]),
        ("as the server likes", vec![]),
        ("a second a bar", vec![("bucket", "1")]),
    ] {
        let mut whole = vec![("from", w.from.as_str()), ("to", w.to.as_str())];
        whole.extend(query);
        all.push(get(format!("counts: {name}"), ADMIN, q("/api/events/counts", &whole)));
    }
    all.push(get(
        "counts: past seven days",
        READS,
        q("/api/events/counts", &[("from", "2026-10-20T00:00:00Z"), ("to", "2026-11-04T00:00:00Z"), ("bucket", "86400")]),
    ));
    all.push(get("counts: a time that is none", ADMIN, q("/api/events/counts", &[("to", "soon")])));
    for filter in ["", "@l = 'Error' and @service = 'shop-api'", "StatusCode >= 500", "has(@x)", "a ="] {
        all.push(get(
            named("counts of a filter", filter),
            VIEWER,
            q("/api/events/counts/stream", &[("filter", filter), ("from", &w.from), ("to", &w.to), ("bucket", "1800")]),
        ));
    }
    for (name, filter, more) in [
        ("all", "", ("limit", "50")),
        ("three of them", "", ("limit", "3")),
        ("of errors", "@l in ['Error', 'Fatal']", ("limit", "50")),
        ("new ones", "", ("newOnly", "true")),
        ("of a filter with a question inside", "@tr in (select @tr where @l = 'Error')", ("limit", "5")),
    ] {
        all.push(get(
            format!("groups: {name}"),
            ADMIN,
            q("/api/events/groups", &[("filter", filter), ("from", &w.from), ("to", &w.to), more]),
        ));
    }
    for query in AGGREGATES {
        all.push(get(
            named("aggregate", query),
            READS,
            q("/api/events/aggregate", &[("filter", query), ("from", &w.from), ("to", &w.to)]),
        ));
    }
    for filter in ["@l = 'Error'", "", "select count(*) group by @l", "@tr in (select @tr where @l = 'Error')"] {
        all.push(get(named("validate", filter), ADMIN, q("/api/events/validate", &[("filter", filter)])));
    }
    all.push(get(
        "validate for a tail",
        ADMIN,
        q("/api/events/validate", &[("filter", "@tr in (select @tr where @l = 'Error')"), ("live", "true")]),
    ));
    // Parentheses may be nested a hundred deep; a chain may be longer.
    let nested = |depth: usize| format!("{}StatusCode = 500{}", "(".repeat(depth), ")".repeat(depth));
    let chain = vec!["Code = 500"; 250].join(" or ") + " or UserId = 7";
    for (name, filter) in [("a hundred deep", nested(100)), ("too deep", nested(101)), ("a long chain", chain)] {
        all.push(get(format!("filter: {name}"), ADMIN, events(&[("filter", &filter), ("count", "2")])));
        all.push(get(format!("validate: {name}"), ADMIN, q("/api/events/validate", &[("filter", &filter)])));
        let count = format!("select count(*) where {filter}");
        all.push(get(
            format!("aggregate: {name}"),
            ADMIN,
            q("/api/events/aggregate", &[("filter", &count), ("from", &w.from), ("to", &w.to)]),
        ));
    }
    all.push(get("an address too long", ADMIN, q("/api/events/validate", &[("filter", &"a".repeat(9_000))])));
    all.push(get(
        "validate with a window",
        ADMIN,
        q("/api/events/validate", &[("filter", "a = 1"), ("from", &w.from), ("to", &w.to)]),
    ));
    all.push(get("validate with a window that is none", ADMIN, "/api/events/validate?filter=a&to=never"));
    for query in QUERIES {
        all.push(get(named("query", query), ADMIN, q("/api/query", &[("q", query), ("from", &w.from), ("to", &w.to)])));
    }
    all.extend([
        get("query: nothing", ADMIN, "/api/query"),
        get(
            "query: of spans, without the right",
            LOGS_ONLY,
            q("/api/query", &[("q", "from spans limit 1"), ("from", &w.from), ("to", &w.to)]),
        ),
        get(
            "query: of spans inside, without the right",
            LOGS_ONLY,
            q("/api/query", &[("q", "from events where @tr in (select @tr from spans) limit 1")]),
        ),
        get("query: of events, without the right", Who::Key("key:read-traces"), q("/api/query", &[("q", "from events limit 1")])),
        get(
            "query: of spans by a key",
            Who::Key("key:read-traces"),
            q("/api/query", &[("q", "select @name from spans limit 2"), ("from", &w.from), ("to", &w.to)]),
        ),
        get("fields of the last day", ADMIN, "/api/query/fields"),
        get("fields of the spans of the last day", ADMIN, "/api/query/fields?source=spans"),
        get("names of properties of the last day", LOGS_ONLY, "/api/events/props"),
        get("services", READS, "/api/events/services"),
        get("logs of a trace", ADMIN, q("/api/traces/«trace:logs»/logs", &[("from", &w.from), ("to", &w.to)])),
        get("stats", ADMIN, "/api/stats"),
        get("stats by a key", READS, "/api/stats"),
    ]);
    // The trace of a log record is known only from the answer before: it is asked first and its answer is not new.
    let first = get(
        "a record of a trace",
        ADMIN,
        q("/api/events", &[("filter", "Target = 'stock' and has(@tr)"), ("from", &w.from), ("to", &w.to), ("count", "1")]),
    )
    .take("trace:logs", "/0/@tr")
    .take("span:logs", "/0/@sp");
    all.insert(0, first);
    all.push(get("logs of a span", MANAGER, q("/api/spans/«span:logs»/logs", &[("from", &w.from), ("to", &w.to)])));
    all.push(get(
        "logs of a span, two",
        ADMIN,
        q("/api/spans/«span:logs»/logs", &[("from", &w.from), ("to", &w.to), ("count", "2")]),
    ));
    all.push(get(
        "logs of a trace, two",
        ADMIN,
        q("/api/traces/«trace:logs»/logs", &[("from", &w.from), ("to", &w.to), ("count", "2")]),
    ));
    all.push(get("logs of a span that is none", ADMIN, "/api/spans/xyz/logs"));
    all.push(get("logs of a trace that is none", ADMIN, "/api/traces/xyz/logs"));
    all.extend(saved());
    all
}

/// Saved queries and the history of searches: each user's own.
fn saved() -> Vec<Step> {
    let query = |name: &str, text: &str| json!({ "name": name, "query": text });
    let mut all = vec![
        get("saved: of the admin", ADMIN, "/api/query/saved"),
        get("saved: of the manager", MANAGER, "/api/query/saved"),
        post("saved: one more", VIEWER, "/api/query/saved", &query("Медленные", "from events where Elapsed > 500"))
            .made("made:query", "/id"),
        post("saved: of the same name", VIEWER, "/api/query/saved", &query("МЕДЛЕННЫЕ", "from events")),
        post("saved: without a name", VIEWER, "/api/query/saved", &query("", "from events")),
        post("saved: too long", VIEWER, "/api/query/saved", &query("long", &"x".repeat(8001))),
        send("saved: changed", VIEWER, "PUT", "/api/query/saved/«made:query»", &query("Slow", "from events where Elapsed > 900")),
        send("saved: another's", MANAGER, "PUT", "/api/query/saved/«made:query»", &query("Slow", "from events")),
        get("saved: after the change", VIEWER, "/api/query/saved"),
        delete("saved: another's, deleted", MANAGER, "/api/query/saved/«made:query»"),
        delete("saved: deleted", VIEWER, "/api/query/saved/«made:query»"),
        delete("saved: deleted twice", VIEWER, "/api/query/saved/«made:query»"),
        get("queries of the AI", ADMIN, "/api/query/ai"),
        delete("a query of the AI that is not there", ADMIN, "/api/query/ai/none"),
    ];
    for scope in ["logs", "traces", "metrics", "query", "", "other"] {
        all.push(get(format!("history: «{scope}»"), ADMIN, q("/api/search-history", &[("scope", scope)])));
    }
    let entry = |query: &str, scope: &str| json!({ "query": query, "scope": scope });
    all.extend(
        (0..12).map(|i| post(format!("history: {i}"), VIEWER, "/api/search-history", &entry(&format!("UserId = {i}"), "logs"))),
    );
    all.extend([
        get("history: after twelve more", VIEWER, "/api/search-history?scope=logs"),
        post("history: an entry of no scope", VIEWER, "/api/search-history", &entry("a", "other")),
        post("history: an empty entry", VIEWER, "/api/search-history", &entry("", "logs")),
        send("history: pinned", VIEWER, "PUT", "/api/search-history/pin", &json!({ "query": "UserId = 5", "pinned": true })),
        delete("history: removed", VIEWER, q("/api/search-history", &[("query", "UserId = 7"), ("scope", "logs")])),
        get("history: at the end", VIEWER, "/api/search-history"),
    ]);
    all
}

/// Deleting events by a filter: the preview, the confirmation, and what the answers are after it.
pub fn deleting(w: &Window) -> Vec<Step> {
    let preview = |filter: &str| json!({ "filter": filter, "from": w.from, "to": w.to });
    vec![
        get("deletions: none yet", ADMIN, "/api/events/deletions"),
        post("deletions: a filter that says nothing", ADMIN, "/api/events/deletions/preview", &preview("*")),
        post("deletions: a filter of the time", ADMIN, "/api/events/deletions/preview", &preview("@t > '2026-11-02'")),
        post(
            "deletions: a filter with a question inside",
            ADMIN,
            "/api/events/deletions/preview",
            &preview("@tr in (select @tr where @l = 'Error')"),
        ),
        post("deletions: no range", ADMIN, "/api/events/deletions/preview", &json!({ "filter": "@l = 'Debug'" })),
        post(
            "deletions: a field nobody knows",
            ADMIN,
            "/api/events/deletions/preview",
            &json!({ "filter": "@l = 'Debug'", "all": true }),
        ),
        post(
            "deletions: a preview",
            ADMIN,
            "/api/events/deletions/preview",
            &preview("@service = 'stock-api' and UserName = 'Alice'"),
        )
        .take("preview", "/preview")
        .take("preview:events", "/events"),
        post("deletions: another count", ADMIN, "/api/events/deletions", &json!({ "preview": 1, "events": 1_000_000 })),
        Step::new(
            "deletions: confirmed",
            ADMIN,
            What::Http(crate::http::Call::post(
                "/api/events/deletions",
                "application/json",
                "{\"preview\":«preview»,\"events\":«preview:events»}",
            )),
        ),
        get(
            "deletions: what is left",
            ADMIN,
            q(
                "/api/events",
                &[("filter", "@service = 'stock-api' and has(UserName)"), ("from", &w.from), ("to", &w.to), ("count", "30")],
            ),
        ),
        Step::new(
            "deletions: done",
            ADMIN,
            What::Until { call: crate::http::Call::get("/api/events/deletions"), holds: "\"state\":\"done\"", seconds: 20 },
        ),
        get(
            "deletions: the count after it",
            ADMIN,
            q("/api/events/aggregate", &[("filter", "select count(*) group by @service"), ("from", &w.from), ("to", &w.to)]),
        ),
    ]
}
