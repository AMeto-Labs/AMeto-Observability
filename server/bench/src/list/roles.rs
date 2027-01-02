//! Who may ask what: every route, asked by everybody who may not.

use serde_json::json;

use crate::step::{LOGS_ONLY, MANAGER, Step, VIEWER, What, Who};

/// One request for each route, with an id nothing has and a body nothing takes: whoever is let in does no harm by it.
const ROUTES: &[&str] = &[
    "GET /api/stats",
    "GET /api/events?from=2020-01-01T00:00:00Z&to=2020-01-01T01:00:00Z",
    "GET /api/events/aggregate?filter=select%20count(*)&from=2020-01-01T00:00:00Z&to=2020-01-01T01:00:00Z",
    "GET /api/events/validate?filter=a",
    "GET /api/events/groups?from=2020-01-01T00:00:00Z&to=2020-01-01T01:00:00Z",
    "GET /api/events/5?t=2020-01-01T00:00:00Z",
    "POST /api/events/export",
    "GET /api/events/deletions",
    "POST /api/events/deletions",
    "POST /api/events/deletions/preview",
    "GET /api/query?q=select",
    "GET /api/query/saved",
    "GET /api/query/ai",
    "DELETE /api/query/ai/none",
    "GET /api/search-history",
    "GET /api/users",
    "GET /api/users/none",
    "POST /api/users",
    "POST /api/users/oauth",
    "PATCH /api/users/none",
    "PATCH /api/users/none/role",
    "PATCH /api/users/none/password",
    "PATCH /api/users/none/blocked",
    "DELETE /api/users/none/sessions",
    "DELETE /api/users/none",
    "GET /api/users/oauth-domains",
    "POST /api/users/oauth-domains",
    "PATCH /api/users/oauth-domains/none",
    "DELETE /api/users/oauth-domains/none",
    "GET /api/auth/keys",
    "POST /api/auth/keys",
    "PATCH /api/auth/keys/none",
    "DELETE /api/auth/keys/none",
    "GET /api/diagnostics",
    "GET /api/retention",
    "PUT /api/retention",
    "GET /api/retention/services",
    "PUT /api/retention/services",
    "GET /api/storage-limit",
    "PUT /api/storage-limit",
    "POST /api/storage-limit/plan",
    "GET /api/alerts/state",
    "GET /api/alerts/history",
    "GET /api/alerts/drafts",
    "POST /api/alerts/drafts/none/approve",
    "DELETE /api/alerts/drafts/none",
    "POST /api/alerts/silences",
    "DELETE /api/alerts/silences/none",
    "DELETE /api/alerts/maintenance/none",
    "POST /api/alerts/validate",
    "POST /api/alerts/preview",
    "POST /api/alerts/draft",
    "POST /api/alerts/test",
    "POST /api/alerts/",
    "PUT /api/alerts/none",
    "DELETE /api/alerts/none",
    "POST /api/alerts/none/ack",
    "GET /api/mcp",
    "PUT /api/mcp/settings",
    "GET /api/mcp/profiles",
    "GET /api/mcp/activity",
    "GET /api/mcp/summary",
    "GET /api/mcp/rules",
    "POST /api/mcp/rules",
    "GET /api/mcp/tools",
    "POST /api/mcp/preview",
    "POST /api/mcp/secret/rotate",
    "GET /api/metrics/names",
    "POST /api/metrics/query",
    "GET /api/traces/stats?from=2020-01-01T00:00:00Z&to=2020-01-01T01:00:00Z",
    "GET /api/traces?limit=1&from=2020-01-01T00:00:00Z&to=2020-01-01T01:00:00Z",
    "POST /api/traces/query",
    "GET /api/replication/nodes",
    "GET /api/system/update",
    "POST /api/system/update/check",
    "POST /api/system/update/download",
    "POST /api/system/update/apply",
    "POST /mcp",
];

pub fn sweep() -> Vec<Step> {
    let people = [
        ("nobody", Who::Nobody),
        ("a viewer", VIEWER),
        ("a viewer of logs", LOGS_ONLY),
        ("a manager", MANAGER),
        ("a key that writes", Who::Key("key:write")),
        ("a key that reads logs", Who::Key("key:read-logs")),
        ("an AI profile", Who::Profile("profile:all")),
    ];
    let mut all = Vec::new();
    for route in ROUTES {
        let (method, path) = route.split_once(' ').expect("a method and a path");
        for (name, who) in people {
            let call = if method == "GET" || method == "DELETE" {
                crate::http::Call { method: method.into(), ..crate::http::Call::get(path) }
            } else {
                // Who may do something about users is looked at after the body was read: there it has to be a body.
                let body = if path.starts_with("/api/users") {
                    json!({ "username": "sweep", "password": "bench-sweep-password-1", "displayName": "Sweep", "email": "sweep@example.com",
                            "provider": "google", "domain": "sweep.example.com", "role": "viewer", "permissions": 1, "blocked": true })
                } else {
                    json!("nothing takes a text")
                };
                crate::http::Call::json(method, path, &body)
            };
            all.push(Step::new(format!("{name}: {route}"), who, What::Http(call)));
        }
    }
    all
}
