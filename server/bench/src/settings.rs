//! The settings every directory of the bench has: users, keys, saved queries, alert rules, AI profiles, terms.
//!
//! They are made through the server's own API, so an old release makes of them what it can. What it refuses is listed in the
//! directory's `bench.json` and nowhere else: a directory of v1.0.0 has no saved queries, and that is no fault.

use serde_json::{Value, json};

use crate::run::USERS;
use crate::step::{ADMIN, MANAGER, Step, VIEWER, post, send};

/// The keys of the directories: what they may do, by the sum of their rights. Test values, for servers on this machine.
pub const KEYS: [(&str, i64, &str); 6] = [
    ("key:all", 63, "bench-key-writes-and-reads-everything"),
    ("key:write", 7, "bench-key-writes-everything-000001"),
    ("key:write-logs", 1, "bench-key-writes-logs-00000000001"),
    ("key:read-logs", 8, "bench-key-reads-logs-000000000001"),
    ("key:read-traces", 16, "bench-key-reads-traces-0000000001"),
    ("key:read-metrics", 32, "bench-key-reads-metrics-000000001"),
];

fn password_of(name: &str) -> &'static str {
    USERS.iter().find(|(n, _)| *n == name).expect("a user of the bench").1
}

/// The key that sends the data: made first, before anything else.
/// All of it, in the order a directory gets it.
#[cfg(test)]
pub fn all() -> Vec<Step> {
    first_keys().into_iter().chain(users()).chain(others()).collect()
}

pub fn first_keys() -> Vec<Step> {
    KEYS.iter()
        .map(|(name, rights, key)| {
            post(
                *name,
                ADMIN,
                "/api/auth/keys",
                &json!({ "name": name, "description": "of the bench", "permissions": rights, "key": key }),
            )
            .take(id_name(name), "/id")
        })
        .collect()
}

/// The variable that holds the id of a key, not the key itself.
pub fn id_name(key: &str) -> &'static str {
    match key {
        "key:all" => "id:key:all",
        "key:write" => "id:key:write",
        "key:write-logs" => "id:key:write-logs",
        "key:read-logs" => "id:key:read-logs",
        "key:read-traces" => "id:key:read-traces",
        _ => "id:key:read-metrics",
    }
}

pub fn users() -> Vec<Step> {
    let user = |name: &'static str, role: &str, scopes: i64, id: &'static str| {
        let body = json!({ "username": name, "password": password_of(name), "role": role, "permissions": scopes });
        post(format!("user {name}"), ADMIN, "/api/users", &body).take(id, "/id")
    };
    vec![
        user("manager", "manager", 11, "id:manager"),
        user("viewer", "viewer", 15, "id:viewer"),
        user("logs-only", "viewer", 1, "id:logs-only"),
        user("blocked", "viewer", 15, "id:blocked"),
        send("block", ADMIN, "PATCH", "/api/users/«id:blocked»/blocked", &json!({ "blocked": true })),
        post(
            "oauth user",
            ADMIN,
            "/api/users/oauth",
            &json!({ "email": "person@example.com", "displayName": "Person Жанна", "provider": "google", "role": "viewer", "permissions": 5 }),
        )
        .take("id:oauth-user", "/id"),
        post(
            "oauth domain",
            ADMIN,
            "/api/users/oauth-domains",
            &json!({ "domain": "example.com", "provider": "google", "role": "manager", "permissions": 3 }),
        )
        .take("id:domain", "/id"),
    ]
}

/// Rules of every kind. None of them fires over the data of a kept directory but the switch that waits for silence.
pub fn rules() -> Vec<(&'static str, Value)> {
    let hook =
        json!({ "type": "webhook", "url": "https://hooks.example.com/ameto", "headers": { "X-Token": "bench-hook-token" } });
    vec![
        (
            "id:rule:count",
            json!({ "name": "Errors of the shop", "enabled": true, "severity": "Critical", "source": "Log", "comparator": "GreaterOrEqual",
                    "threshold": 1_000_000, "windowSeconds": 300, "forSeconds": 60, "cooldownSeconds": 900, "repeatSeconds": 3600,
                    "escalateSeconds": 600, "filter": "@l = 'Error' and @service = 'shop-api'", "channels": [ hook ],
                    "template": "{{name}}: {{value}}" }),
        ),
        (
            "id:rule:groups",
            json!({ "name": "Slow answers, по сервисам", "enabled": true, "severity": "Warning", "source": "Log", "comparator": "GreaterThan",
                    "threshold": 1e9, "windowSeconds": 600, "filter": "has(Elapsed)", "measure": { "kind": "avg", "property": "Elapsed" },
                    "groupBy": [ "@service", "Headers['Api-Key-Id']" ], "perGroup": true, "maxGroups": 5,
                    "channels": [ { "type": "slack", "webhookUrl": "https://hooks.example.com/slack/T0/B0/x" },
                                  { "type": "telegram", "botToken": "1:bench", "chatId": "-100", "minSeverity": "Critical" } ] }),
        ),
        (
            "id:rule:silence",
            json!({ "name": "Stock is silent", "enabled": true, "severity": "Info", "source": "Log", "noData": true, "comparator": "LessThan",
                    "threshold": 1, "windowSeconds": 300, "filter": "@service = 'nobody'", "measure": { "kind": "count" }, "channels": [] }),
        ),
        (
            "id:rule:traces",
            json!({ "name": "p95 of the shop", "enabled": true, "severity": "Warning", "source": "Trace", "comparator": "GreaterThan",
                    "threshold": 900_000, "windowSeconds": 300, "filter": "{ service = \"shop-api\" }", "measure": { "kind": "p95" },
                    "groupBy": [ "name" ], "perGroup": true,
                    "channels": [ { "type": "pagerduty", "routingKey": "bench-routing-key" },
                                  { "type": "smtp", "host": "mail.example.com", "port": 2525, "useSsl": false, "from": "a@example.com",
                                    "to": "b@example.com", "username": "a", "password": "bench-mail-password" } ] }),
        ),
        (
            "id:rule:trace-count",
            json!({ "name": "Traces with an error", "enabled": true, "severity": "Warning", "source": "Trace", "comparator": "GreaterOrEqual",
                    "threshold": 1_000_000, "windowSeconds": 600, "traceSearch": { "service": "shop-api", "status": "Error", "minDurationMs": 0.5 },
                    "channels": [ { "type": "teams", "webhookUrl": "https://hooks.example.com/teams" },
                                  { "type": "discord", "webhookUrl": "https://hooks.example.com/discord" } ] }),
        ),
        (
            "id:rule:metrics",
            json!({ "name": "Requests", "enabled": false, "severity": "Warning", "source": "Metric", "comparator": "GreaterThan", "threshold": 1e12,
                    "windowSeconds": 300, "metric": "http.server.duration", "aggregation": "quantile", "quantile": 0.95,
                    "labels": { "service.name": "shop-api|shop-web" }, "groupBy": [ "http.route" ], "perGroup": true,
                    "channels": [ { "type": "httpflow", "secrets": { "KEY": "bench-flow-secret" }, "steps": [
                        { "name": "token", "method": "POST", "url": "https://hooks.example.com/token", "bodyType": "json",
                          "headers": [ { "key": "X-Key", "value": "{{secret.KEY}}" } ], "body": "{\"rule\":\"{{alert.name}}\"}",
                          "extracts": [ { "var": "token", "source": "json", "expr": "$.access_token" } ] } ] } ] }),
        ),
    ]
}

pub fn others() -> Vec<Step> {
    let mut all = Vec::new();
    for (id, rule) in rules() {
        all.push(post(id, ADMIN, "/api/alerts/", &rule).take(id, "/id"));
    }
    all.extend([
        post("silence", ADMIN, "/api/alerts/silences", &json!({ "ruleId": "«id:rule:count»", "minutes": 52_560_000, "reason": "плановые работы" }))
            .take("id:silence", "/id"),
        post(
            "maintenance",
            ADMIN,
            "/api/alerts/maintenance",
            &json!({ "name": "Nightly", "enabled": false, "daysOfWeek": 65, "startMinuteUtc": 120, "durationMinutes": 90, "maxSeverity": "Warning" }),
        )
        .take("id:maintenance", "/id"),
        send(
            "terms",
            ADMIN,
            "PUT",
            "/api/retention",
            &json!({ "verboseDays": 36500, "debugDays": 36500, "informationDays": 36500, "warningDays": 36500, "errorDays": 36500,
                     "fatalDays": 36500, "metricsDays": 36500, "tracesDays": 36500 }),
        ),
        send(
            "terms of services",
            ADMIN,
            "PUT",
            "/api/retention/services",
            &json!({ "services": [ { "service": "shop-web", "verboseDays": 36000, "informationDays": 36400 }, { "service": "доставка-api", "errorDays": 36500 } ] }),
        ),
        send("storage limit", ADMIN, "PUT", "/api/storage-limit", &json!({ "enabled": false, "maxLogBytes": 1_099_511_627_776_i64, "minFreeBytes": 0 })),
    ]);
    for (who, name) in [(ADMIN, "of the admin"), (MANAGER, "of the manager"), (VIEWER, "of the viewer")] {
        let id = if name == "of the admin" { "id:query" } else { "id:query:other" };
        all.push(
            post(
                format!("query {name}"),
                who,
                "/api/query/saved",
                &json!({ "name": format!("Errors {name}"), "query": "select @service, count(*) where @l = 'Error' group by @service" }),
            )
            .take(id, "/id"),
        );
        for (scope, query) in [
            ("logs", "@l='Error'"),
            ("traces", "{ status = error }"),
            ("metrics", "metric=queue.depth&agg=avg"),
            ("query", "select count(*)"),
        ] {
            all.push(post(
                format!("history {scope} {name}"),
                who,
                "/api/search-history",
                &json!({ "query": query, "scope": scope }),
            ));
        }
        all.push(post(
            format!("history, to be pinned, {name}"),
            who,
            "/api/search-history",
            &json!({ "query": "has(Склад)", "scope": "logs" }),
        ));
        all.push(send(
            format!("history, pinned, {name}"),
            who,
            "PUT",
            "/api/search-history/pin",
            &json!({ "query": "has(Склад)", "pinned": true, "scope": "logs" }),
        ));
    }
    all.extend(mcp());
    all
}

/// Every tool the server has built in.
pub const TOOLS: [&str; 17] = [
    "logs_overview",
    "logs_search",
    "logs_aggregate",
    "logs_query",
    "logs_context",
    "logs_fields",
    "traces_overview",
    "traces_search",
    "traces_get",
    "traces_fields",
    "queries_list",
    "queries_save",
    "metrics_catalog",
    "alerts_list",
    "alerts_history",
    "alerts_preview",
    "alerts_create",
];

fn mcp() -> Vec<Step> {
    vec![
        send(
            "mcp settings",
            ADMIN,
            "PUT",
            "/api/mcp/settings",
            &json!({ "enabled": true, "disabledTools": [], "callsPerMinute": 600, "maxWindowMinutes": 525_600, "maxEvents": 500, "maxConcurrent": 8 }),
        ),
        post(
            "mcp tool",
            ADMIN,
            "/api/mcp/tools",
            &json!({ "name": "orders_by_user", "description": "Orders of one user", "filter": "UserId = {user} and @service = {service}",
                     "parameters": [ { "name": "user", "type": "number", "required": true, "description": "The user's number" },
                                     { "name": "service", "type": "string", "required": false, "description": "A service", "default": "shop-web" } ],
                     "fields": [ "OrderId", "UserId", "Order" ], "defaultWindowMinutes": 1440, "maxEvents": 20, "order": "newest", "published": true }),
        )
        .take("id:tool", "/id"),
        post(
            "mcp profile",
            ADMIN,
            "/api/mcp/profiles",
            &json!({ "name": "Support assistant", "description": "everything", "toolsMode": "builtInAndPublished", "tools": TOOLS, "publishedTools": [ "«id:tool»" ], "maskingMode": "standard", "freeFilters": true,
                     "maxEvents": 100, "maxWindowMinutes": 525_600, "callsPerMinute": 600 }),
        )
        .take("id:profile", "/profile/id")
        .take("profile:all", "/key"),
        post(
            "mcp profile, strict",
            ADMIN,
            "/api/mcp/profiles",
            &json!({ "name": "Строгий", "description": "one service", "toolsMode": "builtInAndPublished", "tools": [ "logs_search", "logs_fields", "traces_search" ],
                     "services": [ "shop-api" ], "maskingMode": "strict", "freeFilters": true, "maxEvents": 20, "maxWindowMinutes": 525_600,
                     "callsPerMinute": 600 }),
        )
        .take("id:profile:strict", "/profile/id")
        .take("profile:strict", "/key"),
        post("mcp rule", ADMIN, "/api/mcp/rules", &json!({ "field": "Card", "action": "keepLast4", "services": [], "signals": [ "logs" ] })).take("id:mask", "/id"),
        post("mcp rule of traces", ADMIN, "/api/mcp/rules", &json!({ "field": "enduser.id", "action": "hash", "services": [ "billing-api" ], "signals": [ "traces" ] })),
    ]
}
