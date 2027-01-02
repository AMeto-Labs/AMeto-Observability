//! Sign-in, users, keys, terms, limits, alerts, updates, the cluster.

use serde_json::{Value, json};

use crate::http::Call;
use crate::process::REPLICATION_SECRET;
use crate::step::{ADMIN, LOGS_ONLY, MANAGER, Step, VIEWER, What, Who, delete, get, post, q, send};
use crate::time::{Instant, MINUTE, SECOND};
use crate::wire::{Val, array_header, map, msgpack};

pub fn reading() -> Vec<Step> {
    vec![
        get("health", Who::Nobody, "/health"),
        get("providers", Who::Nobody, "/api/auth/providers"),
        send("method that is not there", ADMIN, "PUT", "/api/events", &json!({})),
        get("users", ADMIN, "/api/users"),
        get("user", ADMIN, "/api/users/«id:viewer»"),
        get("user: blocked", ADMIN, "/api/users/«id:blocked»"),
        get("user: not there", ADMIN, "/api/users/none"),
        get("oauth domains", ADMIN, "/api/users/oauth-domains"),
        get("keys", ADMIN, "/api/auth/keys"),
        get("keys: as the manager sees them", MANAGER, "/api/auth/keys"),
        get("retention", ADMIN, "/api/retention"),
        get("retention of services", ADMIN, "/api/retention/services"),
        get("storage limit", ADMIN, "/api/storage-limit"),
        get("diagnostics", MANAGER, "/api/diagnostics"),
        get("nodes", MANAGER, "/api/replication/nodes"),
        get("update", ADMIN, "/api/system/update"),
        get("alerts", VIEWER, "/api/alerts/"),
        get("alerts: without the slash", ADMIN, "/api/alerts"),
        get("alert", ADMIN, "/api/alerts/«id:rule:metrics»"),
        get("alert: not there", ADMIN, "/api/alerts/none"),
        get("alerts: silences", VIEWER, "/api/alerts/silences"),
        get("alerts: maintenance", VIEWER, "/api/alerts/maintenance"),
        get("alerts: drafts", ADMIN, "/api/alerts/drafts"),
    ]
}

/// The pages of the client, which every release has of its own.
pub fn pages() -> Vec<Step> {
    vec![
        get("page: the first", Who::Nobody, "/").take("etag", "header:etag"),
        get("page: the first, which has not changed", Who::Nobody, "/").header("If-None-Match", "«etag»"),
        get("page: of the client", Who::Nobody, "/settings/users"),
        get("page: a file that is not there", Who::Nobody, "/no-such-file.js"),
        get("page: an endpoint that is not there", Who::Nobody, "/api/nothing"),
        post("page: sent to", Who::Nobody, "/settings", &json!({})),
        Step::new("page: head", Who::Nobody, What::Http(Call { method: "HEAD".into(), ..Call::get("/") })),
    ]
}

/// Changes of settings, each followed by what the server then says.
pub fn settings() -> Vec<Step> {
    let mut all = sign_in();
    all.extend(users());
    all.extend(keys());
    let terms = |days: i64| {
        json!({ "verboseDays": days, "debugDays": 36000, "informationDays": 36000, "warningDays": 36000, "errorDays": 36000, "fatalDays": 36000,
                "metricsDays": 36000, "tracesDays": 36000 })
    };
    all.extend([
        send("retention: changed", ADMIN, "PUT", "/api/retention", &terms(35_999)),
        send("retention: out of bounds", ADMIN, "PUT", "/api/retention", &terms(0)),
        send("retention: a number in a text", ADMIN, "PUT", "/api/retention", &json!({ "verboseDays": "35998", "debugDays": 36000, "informationDays": 36000, "warningDays": 36000, "errorDays": 36000, "fatalDays": 36000, "metricsDays": 36000, "tracesDays": 36000 })),
        send("retention: half a day", ADMIN, "PUT", "/api/retention", &json!({ "verboseDays": 1.5 })),
        get("retention: after the changes", ADMIN, "/api/retention"),
        send("retention of services: changed", ADMIN, "PUT", "/api/retention/services", &json!({ "services": [ { "service": "shop-api", "errorDays": 36100 }, { "service": "касса", "debugDays": 36400 } ] })),
        send("retention of services: out of bounds", ADMIN, "PUT", "/api/retention/services", &json!({ "services": [ { "service": "a" }, { "service": "b", "fatalDays": 0 } ] })),
        send("retention of services: twice the same", ADMIN, "PUT", "/api/retention/services", &json!({ "services": [ { "service": "a", "fatalDays": 9000 }, { "service": "a", "fatalDays": 9000 } ] })),
        send("retention of services: a field nobody knows", ADMIN, "PUT", "/api/retention/services", &json!({ "services": [ { "service": "a", "warningDay": 9000 } ] })),
        post("retention: run", ADMIN, "/api/retention/run", &json!({})),
        send("storage limit: changed", ADMIN, "PUT", "/api/storage-limit", &json!({ "enabled": false, "maxLogBytes": 5_000_000_000_i64, "minFreeBytes": 7 })),
        send("storage limit: too small", ADMIN, "PUT", "/api/storage-limit", &json!({ "enabled": true, "maxLogBytes": 5, "minFreeBytes": 0 })),
        send("storage limit: below nothing", ADMIN, "PUT", "/api/storage-limit", &json!({ "enabled": false, "maxLogBytes": -1, "minFreeBytes": 0 })),
        post("storage limit: a plan that removes nothing", ADMIN, "/api/storage-limit/plan", &json!({ "enabled": true, "maxLogBytes": 1_099_511_627_776_i64, "minFreeBytes": 0 })),
        post("update: download", ADMIN, "/api/system/update/download", &json!({})),
        post("update: apply", ADMIN, "/api/system/update/apply", &json!({})),
        post("update: check, with no network", ADMIN, "/api/system/update/check", &json!({})),
    ]);
    all.extend(cluster());
    all
}

fn sign_in() -> Vec<Step> {
    let login = |user: &str, password: &str| json!({ "username": user, "password": password });
    let viewer = crate::run::USERS[2].1;
    let blocked = crate::run::USERS[4].1;
    vec![
        post("sign-in: a wrong password", Who::Nobody, "/api/auth/login", &login("viewer", "no")),
        post("sign-in: blocked", Who::Nobody, "/api/auth/login", &login("blocked", blocked))
            .made("made:token:blocked", "/token")
            .made("made:cookie:blocked", "header:set-cookie"),
        post("sign-in: nothing", Who::Nobody, "/api/auth/login", &json!({})),
        post("sign-in", Who::Nobody, "/api/auth/login", &login("viewer", viewer))
            .made("made:token", "/token")
            .made("made:cookie", "header:set-cookie"),
        post("session: renewed without a cookie", Who::Nobody, "/api/auth/refresh", &json!({})),
        post("session: renewed", Who::Nobody, "/api/auth/refresh", &json!({}))
            .header("Cookie", "«made:cookie»")
            .made("made:cookie:next", "header:set-cookie"),
        post("session: ended", Who::Nobody, "/api/auth/logout", &json!({})).header("Cookie", "«made:cookie:next»"),
        post("session: renewed after its end", Who::Nobody, "/api/auth/refresh", &json!({}))
            .header("Cookie", "«made:cookie:next»"),
        get("a token of an ended session", Who::Nobody, "/api/search-history").header("Authorization", "Bearer «made:token»"),
        get("a token that is none", Who::Nobody, "/api/search-history").header("Authorization", "Bearer abc"),
        post("ticket", VIEWER, "/api/auth/sse-ticket", &json!({})).made("made:ticket", "/ticket"),
        get(
            "ticket: used",
            Who::Nobody,
            "/api/events?from=2026-11-02T00:00:00Z&to=2026-11-02T00:01:00Z&count=1&ticket=«made:ticket»",
        ),
        get(
            "ticket: used twice",
            Who::Nobody,
            "/api/events?from=2026-11-02T00:00:00Z&to=2026-11-02T00:01:00Z&count=1&ticket=«made:ticket»",
        ),
        get("oauth: google", Who::Nobody, "/api/auth/oauth/google"),
        get("oauth: with a question", Who::Nobody, "/api/auth/oauth/google?consent=1"),
        get("oauth: not set up", Who::Nobody, "/api/auth/oauth/microsoft"),
        get("oauth: nobody knows", Who::Nobody, "/api/auth/oauth/other"),
    ]
}

fn users() -> Vec<Step> {
    vec![
        post(
            "user: made",
            ADMIN,
            "/api/users",
            &json!({ "username": "Новый", "password": "bench-new-password-1", "role": "viewer", "permissions": 9 }),
        )
        .made("made:user", "/id"),
        post("user: of the same name", ADMIN, "/api/users", &json!({ "username": "новый", "password": "bench-new-password-1" }))
            .made("made:user:2", "/id"),
        post(
            "user: of a role nobody knows",
            ADMIN,
            "/api/users",
            &json!({ "username": "x", "password": "bench-new-password-1", "role": "king" }),
        )
        .made("made:user:3", "/id"),
        post("user: without a password", ADMIN, "/api/users", &json!({ "username": "y", "password": "" })),
        send("user: role", ADMIN, "PATCH", "/api/users/«made:user»/role", &json!({ "role": "manager" })),
        send("user: a role nobody knows", ADMIN, "PATCH", "/api/users/«made:user»/role", &json!({ "role": "king" })),
        send("user: changed", ADMIN, "PATCH", "/api/users/«made:user»", &json!({ "displayName": "Имя", "permissions": 7 })),
        send("user: password", ADMIN, "PATCH", "/api/users/«made:user»/password", &json!({ "password": "bench-new-password-2" })),
        send("user: a password too short", ADMIN, "PATCH", "/api/users/«made:user»/password", &json!({ "password": "" })),
        send("user: blocked now", ADMIN, "PATCH", "/api/users/«made:user»/blocked", &json!({ "blocked": true })),
        send("user: one's own account", ADMIN, "PATCH", "/api/users/none/blocked", &json!({ "blocked": true })),
        delete("user: sessions", ADMIN, "/api/users/«made:user»/sessions"),
        get("user: after the changes", ADMIN, "/api/users/«made:user»"),
        delete("user: deleted", ADMIN, "/api/users/«made:user»"),
        delete("user: deleted twice", ADMIN, "/api/users/«made:user»"),
        post(
            "oauth user: made",
            ADMIN,
            "/api/users/oauth",
            &json!({ "email": "other@example.com", "provider": "microsoft", "role": "viewer" }),
        )
        .made("made:oauth-user", "/id"),
        post(
            "oauth user: twice",
            ADMIN,
            "/api/users/oauth",
            &json!({ "email": "OTHER@example.com", "provider": "microsoft", "role": "viewer" }),
        ),
        post("oauth user: no address", ADMIN, "/api/users/oauth", &json!({ "email": "other" })).made("made:user:4", "/id"),
        delete("oauth user: deleted", ADMIN, "/api/users/«made:oauth-user»"),
        post(
            "oauth domain: made",
            ADMIN,
            "/api/users/oauth-domains",
            &json!({ "domain": "@Example.ORG", "provider": "microsoft", "role": "viewer", "permissions": 1 }),
        )
        .made("made:domain", "/id"),
        post(
            "oauth domain: twice",
            ADMIN,
            "/api/users/oauth-domains",
            &json!({ "domain": "example.org", "provider": "microsoft" }),
        ),
        post("oauth domain: nothing", ADMIN, "/api/users/oauth-domains", &json!({ "domain": "" })),
        send(
            "oauth domain: changed",
            ADMIN,
            "PATCH",
            "/api/users/oauth-domains/«made:domain»",
            &json!({ "role": "manager", "permissions": 15 }),
        ),
        get("oauth domains: after the changes", ADMIN, "/api/users/oauth-domains"),
        delete("oauth domain: deleted", ADMIN, "/api/users/oauth-domains/«made:domain»"),
        delete("oauth domain: deleted twice", ADMIN, "/api/users/oauth-domains/«made:domain»"),
    ]
}

fn keys() -> Vec<Step> {
    vec![
        post("key: of the server's making", ADMIN, "/api/auth/keys", &json!({ "name": "made" }))
            .made("made:key:own", "/id")
            .made("made:key:value", "/key"),
        get("key: a new one reads nothing", Who::Key("made:key:value"), "/api/events/services"),
        delete("key: of the server's making, deleted", ADMIN, "/api/auth/keys/«made:key:own»"),
        get("key: after its end", Who::Key("made:key:value"), "/api/events/validate?filter=a%20%3D%201"),
        post("key: made", ADMIN, "/api/auth/keys", &json!({ "name": "made", "key": "bench-key-made-during-the-run" }))
            .made("made:key", "/id")
            .take("made:key:given", "/key"),
        post("key: of the same value", ADMIN, "/api/auth/keys", &json!({ "name": "again", "key": "«key:all»" })),
        post("key: without a name", ADMIN, "/api/auth/keys", &json!({ "name": "" })),
        post("key: more than the manager sees", MANAGER, "/api/auth/keys", &json!({ "name": "wide", "permissions": 63 })),
        post(
            "key: of the manager",
            MANAGER,
            "/api/auth/keys",
            &json!({ "name": "narrow", "permissions": 9, "key": "bench-key-of-the-manager" }),
        )
        .made("made:key:manager", "/id"),
        send("key: changed", ADMIN, "PATCH", "/api/auth/keys/«made:key»", &json!({ "name": "Переименован", "permissions": 8 })),
        get("key: it reads now", Who::Key("made:key:given"), "/api/events/validate?filter=a%20%3D%201"),
        send("key: changed by the manager", MANAGER, "PATCH", "/api/auth/keys/«id:key:all»", &json!({ "name": "mine" })),
        get("keys: after the changes", ADMIN, "/api/auth/keys"),
        delete("key: deleted", ADMIN, "/api/auth/keys/«made:key»"),
        delete("key: deleted twice", ADMIN, "/api/auth/keys/«made:key»"),
        delete("key: of the manager, deleted", MANAGER, "/api/auth/keys/«made:key:manager»"),
    ]
}

/// What a peer of a cluster sends. The segment itself is a file the C# server wrote as node 7.
fn cluster() -> Vec<Step> {
    let ping = json!({ "nodeId": 7, "address": "http://127.0.0.1:9", "timestamp": "2026-11-02T00:00:00Z" });
    let segment = |name: &str, path: &str, body: &[u8]| {
        Step::new(name, Who::Nobody, What::Http(Call::post(path, "application/octet-stream", body)))
            .header("X-Ameto-Replication", REPLICATION_SECRET)
    };
    let whole = crate::assets::peer_segment();
    vec![
        post("peer: ping without the secret", Who::Nobody, "/api/replication/ping", &ping),
        post("peer: ping with another", Who::Nobody, "/api/replication/ping", &ping).header("X-Ameto-Replication", "other"),
        post("peer: ping", Who::Nobody, "/api/replication/ping", &ping).header("X-Ameto-Replication", REPLICATION_SECRET),
        get("nodes: with the peer", ADMIN, "/api/replication/nodes"),
        segment("peer: a segment that is none", "/api/replication/segments/7/1", b"not a segment"),
        segment("peer: an address that is none", "/api/replication/segments/x/1", b""),
        segment("peer: a segment cut short", "/api/replication/segments/7/1", &whole[..whole.len() / 2]),
        segment("peer: a segment", "/api/replication/segments/7/1", &whole),
        segment("peer: the same again", "/api/replication/segments/7/1", &whole),
        get(
            "peer: its events",
            ADMIN,
            q("/api/events", &[("from", "2026-10-01T00:00:00Z"), ("to", "2026-10-02T00:00:00Z"), ("count", "50")]),
        ),
    ]
}

/// A rule that fires over events sent during the run, to channels of every kind that leads to the sink.
fn live_rule(filter: &str) -> Value {
    json!({
        "name": "Живое правило", "enabled": true, "severity": "Critical", "source": "Log", "comparator": "GreaterOrEqual", "threshold": 2,
        "windowSeconds": 3600, "filter": filter, "measure": { "kind": "count" }, "groupBy": [ "Region" ], "perGroup": true,
        "channels": channels(),
    })
}

fn channels() -> Value {
    json!([
        { "type": "webhook", "url": "http://127.0.0.1:«sink»/webhook", "headers": { "X-Token": "bench-token" } },
        { "type": "slack", "webhookUrl": "http://127.0.0.1:«sink»/slack" },
        { "type": "discord", "webhookUrl": "http://127.0.0.1:«sink»/discord" },
        { "type": "teams", "webhookUrl": "http://127.0.0.1:«sink»/teams" },
        { "type": "smtp", "host": "127.0.0.1", "port": "«sink-mail»", "useSsl": false, "from": "ameto@example.com", "to": "ops@example.com" },
        { "type": "httpflow", "secrets": { "KEY": "bench-flow-secret" }, "steps": [
            { "name": "token", "method": "POST", "url": "http://127.0.0.1:«sink»/token", "headers": [ { "key": "X-Key", "value": "{{secret.KEY}}" } ],
              "bodyType": "form", "body": "name={{alert.name}}", "extracts": [ { "var": "token", "source": "json", "expr": "$.access_token" }, { "var": "ticket", "source": "header", "expr": "X-Ticket" } ] },
            { "name": "send", "method": "PUT", "url": "http://127.0.0.1:«sink»/flow?rule={{alert.name}}", "headers": [ { "key": "Authorization", "value": "Bearer {{token}}" } ],
              "bodyType": "json", "body": "{\"text\":\"{{alert.message}}\",\"ticket\":\"{{ticket}}\",\"value\":{{alert.value}}}" } ] },
    ])
}

/// Events of one service that the rules below count.
fn live_events(at: Instant) -> Call {
    let mut body = Vec::new();
    array_header(&mut body, 5);
    for (i, region) in ["eu", "eu", "eu", "<kz> & \"co\"", "<kz> & \"co\""].iter().enumerate() {
        let event = map([
            ("@t", Val::from(at.plus(i as i64 * SECOND).iso())),
            ("@l", "Error".into()),
            ("@service", "bench-alerts".into()),
            ("@mt", "Something broke in {Region}".into()),
            ("Region", (*region).into()),
        ]);
        msgpack(&mut body, &event);
    }
    Call::post("/api/events", "application/x-msgpack", body)
}

pub fn alerts(now: Instant) -> Vec<Step> {
    let filter = "@service = 'bench-alerts'";
    let rule = live_rule(filter);
    let changed = |name: &str, value: Value| {
        let mut rule = rule.clone();
        rule[name] = value;
        rule
    };
    let trace = json!({ "name": "t", "source": "Trace", "filter": "{ status = error }", "measure": { "kind": "errorRate" }, "groupBy": [ "service" ], "comparator": "GreaterThan", "threshold": 5 });
    let mut all = vec![
        post("rule: valid", ADMIN, "/api/alerts/validate", &rule),
        post("rule: valid, of traces", ADMIN, "/api/alerts/validate", &trace),
    ];
    for (name, body) in [
        ("a filter that does not parse", changed("filter", json!("a ="))),
        ("a measure of nothing", changed("measure", json!({ "kind": "avg" }))),
        ("a measure nobody knows", changed("measure", json!({ "kind": "median", "property": "a" }))),
        ("five keys", changed("groupBy", json!(["a", "b", "c", "d", "e"]))),
        ("a source nobody knows", changed("source", json!("Mail"))),
        ("a mask with nothing behind it", changed("channels", json!([ { "type": "slack", "webhookUrl": "********" } ]))),
        (
            "TraceQL that does not parse",
            json!({ "name": "t", "source": "Trace", "filter": "{ status = eror }", "measure": { "kind": "count" } }),
        ),
        ("a search of traces that is refused", json!({ "name": "t", "source": "Trace", "traceSearch": { "httpStatus": "50O" } })),
        (
            "an aggregation nobody knows",
            json!({ "name": "m", "source": "Metric", "metric": "queue.depth", "aggregation": "median" }),
        ),
        (
            "a quantile out of bounds",
            json!({ "name": "m", "source": "Metric", "metric": "queue.depth", "aggregation": "quantile", "quantile": 1.5 }),
        ),
    ] {
        all.push(post(format!("rule: refused, {name}"), ADMIN, "/api/alerts/validate", &body));
    }
    for query in ["@l = 'Error'", "select avg(Elapsed), count(*) where @l = 'Error' group by @service", "select", "timeout"] {
        all.push(post(format!("rule: from the Logs page, {query}"), ADMIN, "/api/alerts/draft", &json!({ "query": query })));
    }
    all.extend([
        // The state the silent rule of the directory is in, once it was checked.
        Step::new("alerts: state of the directory's rules", ADMIN, What::Until { call: Call::get("/api/alerts/state"), holds: "\"state\":\"Firing\"", seconds: 40 }),
        Step::new("events for the rule", Who::Key("key:write"), What::Http(live_events(now.plus(-10 * MINUTE)))),
        post("rule: preview", ADMIN, "/api/alerts/preview", &rule),
        post("rule: preview of the past", ADMIN, "/api/alerts/preview", &changed("range", json!("1h"))),
        post("rule: preview of traces", ADMIN, "/api/alerts/preview", &trace),
        post("rule: preview of a count of traces", ADMIN, "/api/alerts/preview", &json!({ "name": "t", "source": "Trace", "traceSearch": { "service": "bench-sent" }, "threshold": 1, "windowSeconds": 3600 })),
        post("rule: preview of a metric", ADMIN, "/api/alerts/preview", &json!({ "name": "m", "source": "Metric", "metric": "bench.sent", "aggregation": "avg", "threshold": 1, "windowSeconds": 3600 })),
        post("rule: test of its channels", ADMIN, "/api/alerts/test", &rule),
        Step::new("rule: what the test sent", Who::Nobody, What::Sink { count: 7, seconds: 20 }),
        post("rule: made", ADMIN, "/api/alerts/", &rule).made("made:rule", "/id"),
        Step::new("rule: what it sent when it fired", Who::Nobody, What::Sink { count: 7, seconds: 45 }),
        Step::new("rule: its state", MANAGER, What::Until { call: Call::get("/api/alerts/state"), holds: "bench-alerts-never", seconds: 0 }).take("group", "/0/groups/0/id"),
        get("rule: its history", VIEWER, "/api/alerts/history?limit=5"),
        post("rule: acknowledged", MANAGER, "/api/alerts/«made:rule»/ack", &json!({})),
        post("rule: a group acknowledged", MANAGER, "/api/alerts/«made:rule»/ack?group=0000000000000000", &json!({})),
        delete("rule: a group not acknowledged", MANAGER, "/api/alerts/«made:rule»/ack?group=0000000000000000"),
        delete("rule: not acknowledged", MANAGER, "/api/alerts/«made:rule»/ack"),
        post("rule: silenced", MANAGER, "/api/alerts/silences", &json!({ "ruleId": "«made:rule»", "minutes": 30, "reason": "тихо" })).made("made:silence", "/id"),
        post("rule: a silence of no rule", MANAGER, "/api/alerts/silences", &json!({ "ruleId": "", "minutes": 30 })),
        get("silences: with the new one", VIEWER, "/api/alerts/silences"),
        delete("silence: deleted", MANAGER, "/api/alerts/silences/«made:silence»"),
        delete("rule: a group that is not there", MANAGER, "/api/alerts/«made:rule»/groups/0000000000000000"),
        post("maintenance: made", MANAGER, "/api/alerts/maintenance", &json!({ "name": "Окно", "enabled": false, "startMinuteUtc": 9999, "durationMinutes": 0 })).made("made:window", "/id"),
        send("maintenance: changed", MANAGER, "PUT", "/api/alerts/maintenance/«made:window»", &json!({ "name": "Window", "enabled": false, "daysOfWeek": 3 })),
        get("maintenance: after the changes", VIEWER, "/api/alerts/maintenance"),
        delete("maintenance: deleted", MANAGER, "/api/alerts/maintenance/«made:window»"),
        send("rule: changed, its secrets kept", ADMIN, "PUT", "/api/alerts/«id:rule:count»", &json!({
            "name": "Errors of the shop, 2", "severity": "Info", "source": "Log", "comparator": "GreaterThan", "threshold": 2_000_000, "filter": "@l = 'Error'",
            "channels": [ { "type": "webhook", "ref": 0, "url": "https://hooks.example.com/ameto", "headers": { "X-Token": "********" } } ] })),
        send("rule: a secret sent elsewhere", ADMIN, "PUT", "/api/alerts/«id:rule:count»", &json!({
            "name": "x", "source": "Log", "filter": "@l = 'Error'",
            "channels": [ { "type": "webhook", "ref": 0, "url": "https://other.example.com/ameto", "headers": { "X-Token": "********" } } ] })),
        get("rule: after the change", ADMIN, "/api/alerts/«id:rule:count»"),
        send("rule: of one that is not there", ADMIN, "PUT", "/api/alerts/none", &rule),
        delete("rule: deleted", ADMIN, "/api/alerts/«made:rule»"),
        delete("rule: deleted twice", ADMIN, "/api/alerts/«made:rule»"),
        // Its incident is closed at the receivers.
        Step::new("rule: what it sent when it was deleted", Who::Nobody, What::Sink { count: 7, seconds: 45 }),
    ]);
    all
}

/// What spoils the run for everything after it.
pub fn last() -> Vec<Step> {
    vec![
        send(
            "user: a scope taken away",
            ADMIN,
            "PATCH",
            "/api/users/«id:logs-only»",
            &json!({ "displayName": "Logs no more", "permissions": 2 }),
        ),
        get("a token of more than its user has", LOGS_ONLY, "/api/events/services"),
        Step::new(
            "sign-in: too many",
            Who::Nobody,
            What::Repeat {
                call: Call::json("POST", "/api/auth/login", &json!({ "username": "nobody", "password": "x" })),
                until: 429,
                times: 25,
            },
        ),
    ]
}
