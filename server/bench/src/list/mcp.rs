//! The endpoint for AI assistants: every tool, and the settings of it all.

use serde_json::{Value, json};

use super::Window;
use crate::step::{ADMIN, Step, Who, delete, get, post, q, send};

const ALL: Who = Who::Profile("profile:all");
const STRICT: Who = Who::Profile("profile:strict");

fn rpc(name: &str, who: Who, method: &str, params: &Value) -> Step {
    post(name, who, "/mcp", &json!({ "jsonrpc": "2.0", "id": 1, "method": method, "params": params }))
        .header("Accept", "application/json, text/event-stream")
}

fn tool(name: &str, who: Who, tool: &str, arguments: &Value) -> Step {
    rpc(&format!("mcp {tool}: {name}"), who, "tools/call", &json!({ "name": tool, "arguments": arguments }))
}

pub fn reading(w: &Window) -> Vec<Step> {
    let within = |more: Value| {
        let mut all = json!({ "from": w.from, "to": w.to });
        for (name, value) in more.as_object().expect("an object") {
            all[name] = value.clone();
        }
        all
    };
    vec![
        rpc("mcp: hello", ALL, "initialize", &crate::run::hello()),
        rpc(
            "mcp: hello of a protocol nobody knows",
            ALL,
            "initialize",
            &json!({ "protocolVersion": "1999-01-01", "capabilities": {}, "clientInfo": { "name": "bench", "version": "1" } }),
        ),
        rpc("mcp: tools", ALL, "tools/list", &json!({})),
        rpc("mcp: tools of the strict one", STRICT, "tools/list", &json!({})),
        rpc("mcp: a method nobody knows", ALL, "tools/other", &json!({})),
        rpc("mcp: without a session", ALL, "tools/list", &json!({})).header("Mcp-Session-Id", ""),
        rpc("mcp: in a session nobody opened", ALL, "tools/list", &json!({})).header("Mcp-Session-Id", "none"),
        rpc("mcp: without a key", Who::Nobody, "tools/list", &json!({})),
        rpc("mcp: with a key for data", Who::Key("key:all"), "tools/list", &json!({})),
        tool("whole window", ALL, "logs_overview", &within(json!({}))),
        tool("of a service", ALL, "logs_overview", &within(json!({ "service": "shop-api" }))),
        tool("of the strict one", STRICT, "logs_overview", &within(json!({}))),
        tool("errors", ALL, "logs_search", &within(json!({ "filter": "@l = 'Error'", "limit": 10 })))
            .take("ref", "ref")
            .made("made:cursor", "cursor"),
        tool(
            "errors, the next page",
            ALL,
            "logs_search",
            &within(json!({ "filter": "@l = 'Error'", "limit": 10, "cursor": "«made:cursor»" })),
        ),
        tool(
            "a cursor of another question",
            ALL,
            "logs_search",
            &within(json!({ "filter": "@l = 'Fatal'", "cursor": "«made:cursor»" })),
        ),
        tool("around an event", ALL, "logs_context", &json!({ "ref": "«ref»" })),
        tool(
            "around an event, of its service alone",
            ALL,
            "logs_context",
            &json!({ "ref": "«ref»", "before": 2, "after": 1, "scope": "service" }),
        ),
        tool("cards and addresses are hidden", ALL, "logs_search", &within(json!({ "filter": "has(Card)", "limit": 5 }))),
        tool(
            "fields, oldest first",
            ALL,
            "logs_search",
            &within(json!({ "filter": "has(UserId)", "fields": [ "UserId", "Count" ], "order": "oldest", "limit": 5 })),
        ),
        tool("by levels", ALL, "logs_search", &within(json!({ "levels": [ "Fatal" ], "service": "shop-web", "limit": 5 }))),
        tool("a hidden field is not searched", ALL, "logs_search", &within(json!({ "filter": "contains(Card, '4111')" }))),
        tool("a mistake", ALL, "logs_search", &within(json!({ "filter": "a =" }))),
        tool("of the strict one", STRICT, "logs_search", &within(json!({ "filter": "@l = 'Error'", "limit": 5 }))),
        tool("a count", ALL, "logs_aggregate", &within(json!({ "query": "select count(*), avg(Elapsed) group by @service" }))),
        tool("no select", ALL, "logs_aggregate", &within(json!({ "query": "@l = 'Error'" }))),
        tool(
            "rows",
            ALL,
            "logs_query",
            &within(json!({ "query": "select @t, OrderId, Order.Amount from events where has(OrderId) limit 5" })),
        ),
        tool(
            "spans",
            ALL,
            "logs_query",
            &within(json!({ "query": "select @service, count(*) as n, p95(@duration) as p95 from spans group by @service" })),
        ),
        tool("a ref that is none", ALL, "logs_context", &json!({ "ref": "abc" })),
        tool("of the window", ALL, "logs_fields", &within(json!({}))),
        tool("of the window", ALL, "traces_overview", &within(json!({}))),
        tool("errors", ALL, "traces_search", &within(json!({ "filter": "{ status = error }", "limit": 5 })))
            .made("made:cursor:traces", "cursor"),
        tool(
            "errors, the next page",
            ALL,
            "traces_search",
            &within(json!({ "filter": "{ status = error }", "limit": 5, "cursor": "«made:cursor:traces»" })),
        ),
        tool("addresses are hidden", ALL, "traces_search", &within(json!({ "filter": "{ .enduser.id != nil }", "limit": 3 }))),
        tool("a mistake", ALL, "traces_search", &within(json!({ "filter": "{ status = eror }" }))),
        tool("of a trace", ALL, "traces_get", &json!({ "trace": "«trace:logs»" })),
        tool("of a span", ALL, "traces_get", &json!({ "trace": "«trace:logs»", "span": "«span:logs»" })),
        tool("without attributes", ALL, "traces_get", &json!({ "trace": "«trace:logs»", "attributes": "none" })),
        tool("of the window", ALL, "traces_fields", &within(json!({}))),
        tool("all", ALL, "metrics_catalog", &json!({})),
        tool("one", ALL, "metrics_catalog", &json!({ "metric": "http.server.requests" })),
        tool("found", ALL, "metrics_catalog", &json!({ "search": "queue" })),
        tool("none yet", ALL, "queries_list", &json!({})),
        tool(
            "saved",
            ALL,
            "queries_save",
            &json!({ "name": "Ошибки по сервисам", "query": "select @service, count(*) where @l = 'Error' group by @service" }),
        ),
        tool("a mistake", ALL, "queries_save", &json!({ "name": "x", "query": "select" })),
        tool("after one was saved", ALL, "queries_list", &json!({})),
        get("queries of the AI: with the saved one", ADMIN, "/api/query/ai").made("made:ai-query", "/0/id"),
        delete("queries of the AI: removed", ADMIN, "/api/query/ai/«made:ai-query»"),
        tool("one rule", ALL, "alerts_list", &json!({ "rule": "«id:rule:metrics»" })),
        tool(
            "of a day long past",
            ALL,
            "alerts_history",
            &json!({ "from": "2026-11-01T00:00:00Z", "to": "2026-11-02T00:00:00Z" }),
        ),
        tool("a mistake", ALL, "alerts_preview", &json!({ "signal": "logs", "filter": "a =", "threshold": 1 })),
        tool(
            "a draft",
            ALL,
            "alerts_create",
            &json!({ "name": "Ошибки оплаты", "why": "они приходят пачками", "signal": "logs", "filter": "@l = 'Error' and @service = 'billing-api'", "group_by": [ "@service" ], "comparator": ">=", "threshold": 5, "window": "10m", "severity": "critical" }),
        ),
        get("drafts: with the new one", ADMIN, "/api/alerts/drafts").made("made:draft", "/0/id"),
        post(
            "draft: approved without a name",
            ADMIN,
            "/api/alerts/drafts/«made:draft»/approve",
            &json!({ "source": "Log", "filter": "a =" }),
        ),
        post(
            "draft: approved",
            ADMIN,
            "/api/alerts/drafts/«made:draft»/approve",
            &json!({ "name": "Approved", "enabled": false, "source": "Log", "filter": "@l = 'Error'", "threshold": 5 }),
        ),
        post(
            "draft: approved twice",
            ADMIN,
            "/api/alerts/drafts/«made:draft»/approve",
            &json!({ "name": "Approved", "source": "Log", "filter": "@l = 'Error'" }),
        ),
        delete("draft: its rule, deleted", ADMIN, "/api/alerts/«made:draft»"),
        tool(
            "another draft",
            ALL,
            "alerts_create",
            &json!({ "name": "Draft", "why": "to be rejected", "signal": "traces", "measure": "p95", "threshold": 900 }),
        ),
        get("drafts: with another", ADMIN, "/api/alerts/drafts").made("made:draft:2", "/0/id"),
        delete("draft: rejected", ADMIN, "/api/alerts/drafts/«made:draft:2»"),
        tool("a published one", ALL, "orders_by_user", &within(json!({ "user": 7 }))),
        tool("a published one, without what it needs", ALL, "orders_by_user", &json!({})),
        tool("nobody knows", ALL, "no_such_tool", &json!({})),
    ]
}

pub fn settings() -> Vec<Step> {
    vec![
        get("mcp settings", ADMIN, "/api/mcp"),
        get("mcp settings: summary", ADMIN, "/api/mcp/summary"),
        get("mcp settings: profiles", ADMIN, "/api/mcp/profiles"),
        get("mcp settings: tools", ADMIN, "/api/mcp/tools"),
        get("mcp settings: tools of a profile", ADMIN, "/api/mcp/profiles/«id:profile:strict»/tools"),
        get("mcp settings: rules", ADMIN, "/api/mcp/rules"),
        get("mcp settings: packs", ADMIN, "/api/mcp/rules/packs"),
        get("mcp settings: usage", ADMIN, "/api/mcp/tools/usage?days=1"),
        get("mcp settings: activity", ADMIN, "/api/mcp/activity?count=100"),
        get("mcp settings: activity of traces", ADMIN, "/api/mcp/activity?signal=traces&count=5"),
        get("mcp settings: activity of nothing", ADMIN, "/api/mcp/activity?signal=mail"),
        get("mcp settings: activity of a profile", ADMIN, "/api/mcp/activity?profile=«id:profile:strict»&count=3")
            .take("ticks:activity", "/calls/2/at")
            .take("id:activity", "/calls/2/id"),
        get(
            "mcp settings: activity of a profile, the next page",
            ADMIN,
            "/api/mcp/activity?profile=«id:profile:strict»&count=3&afterTs=«ticks:activity»&afterId=«id:activity»",
        ),
        get("mcp settings: refusals of a tool", ADMIN, "/api/mcp/activity?tool=logs_search&status=Refused&count=5"),
        get("mcp settings: activity of a day long past", ADMIN, q("/api/mcp/activity", &[("from", "2026-11-01T00:00:00Z"), ("to", "2026-11-02T00:00:00Z")])),
        get("mcp settings: activity of no time", ADMIN, "/api/mcp/activity?from=never"),
        get("mcp settings: summary of two hours", ADMIN, "/api/mcp/summary?hours=2"),
        send("mcp settings: a detector nobody knows", ADMIN, "PUT", "/api/mcp/settings", &json!({ "detectors": [ "mood" ] })),
        send("mcp settings: detectors", ADMIN, "PUT", "/api/mcp/settings", &json!({ "detectors": [ "email" ], "maxEvents": 400 })),
        post("mcp profile: made", ADMIN, "/api/mcp/profiles", &json!({ "name": "Second", "maskingMode": "strict", "freeFilters": false, "tools": [ "logs_search", "logs_overview" ] })).made("made:profile", "/profile/id").made("made:profile:key", "/key").made("made:profile:preview", "/profile/keyPreview"),
        tool("not for a profile without free filters", Who::Profile("made:profile:key"), "logs_search", &json!({ "filter": "@l = 'Error'" })),
        tool("for a profile without free filters", Who::Profile("made:profile:key"), "logs_overview", &json!({ "from": "2026-11-02T00:00:00Z", "to": "2026-11-02T02:00:00Z" })),
        post("mcp profile: without a name", ADMIN, "/api/mcp/profiles", &json!({ "name": "" })),
        send("mcp profile: changed", ADMIN, "PUT", "/api/mcp/profiles/«made:profile»", &json!({ "name": "Третий", "services": [ "shop-web" ] })),
        send("mcp profile: a mode nobody knows", ADMIN, "PUT", "/api/mcp/profiles/«made:profile»", &json!({ "maskingMode": "loose" })),
        post("mcp profile: another key", ADMIN, "/api/mcp/profiles/«made:profile»/rotate-key", &json!({})).made("made:profile:key:2", "/key"),
        rpc("mcp: with the key before", Who::Profile("made:profile:key"), "tools/list", &json!({})),
        rpc("mcp: with the new key", Who::Profile("made:profile:key:2"), "tools/list", &json!({})),
        delete("mcp: the session ended", Who::Profile("made:profile:key:2"), "/mcp"),
        rpc("mcp: in a session that ended", Who::Profile("made:profile:key:2"), "tools/list", &json!({})),
        delete("mcp profile: deleted", ADMIN, "/api/mcp/profiles/«made:profile»"),
        delete("mcp profile: deleted twice", ADMIN, "/api/mcp/profiles/«made:profile»"),
        post("mcp rule: made", ADMIN, "/api/mcp/rules", &json!({ "field": "Склад", "action": "remove" })).made("made:mask", "/id"),
        post("mcp rule: an action nobody knows", ADMIN, "/api/mcp/rules", &json!({ "field": "a", "action": "burn" })),
        post("mcp rule: without a field", ADMIN, "/api/mcp/rules", &json!({ "field": "", "action": "hash" })),
        send("mcp rule: changed", ADMIN, "PUT", "/api/mcp/rules/«made:mask»", &json!({ "field": "Склад", "action": "hash", "signals": [ "logs", "traces" ] })),
        delete("mcp rule: deleted", ADMIN, "/api/mcp/rules/«made:mask»"),
        post("mcp pack: not there", ADMIN, "/api/mcp/rules/packs/none", &json!({})),
        post("mcp tool: made", ADMIN, "/api/mcp/tools", &json!({ "name": "errors_of", "description": "d", "filter": "@l = 'Error' and @service = {service}", "parameters": [ { "name": "service", "type": "string", "required": true } ], "published": false })).made("made:tool", "/id"),
        post("mcp tool: a name that is taken", ADMIN, "/api/mcp/tools", &json!({ "name": "logs_search", "description": "d", "filter": "@l = 'Error'" })),
        post("mcp tool: a parameter nobody named", ADMIN, "/api/mcp/tools", &json!({ "name": "wrong", "description": "d", "filter": "a = {b}" })),
        send("mcp tool: changed", ADMIN, "PUT", "/api/mcp/tools/«made:tool»", &json!({ "name": "errors_of", "description": "changed", "filter": "@l = 'Fatal' and @service = {service}", "parameters": [ { "name": "service", "type": "enum", "values": [ "shop-api", "shop-web" ], "required": true } ] })),
        post("mcp tool: tried", ADMIN, "/api/mcp/tools/test", &json!({ "profileId": "«id:profile»", "arguments": { "service": "shop-api", "from": "2026-11-02T00:00:00Z", "to": "2026-11-02T02:00:00Z" }, "tool": { "name": "tried", "description": "d", "filter": "@l = 'Error' and @service = {service}", "parameters": [ { "name": "service", "type": "string", "required": true } ], "maxEvents": 3 } })),
        post("mcp tool: tried as nobody", ADMIN, "/api/mcp/tools/test", &json!({ "tool": { "name": "tried", "filter": "a = 1" } })),
        delete("mcp tool: deleted", ADMIN, "/api/mcp/tools/«made:tool»"),
        post("mcp preview: of no signal", ADMIN, "/api/mcp/preview", &json!({ "signal": "metrics" })),
        post("mcp preview: a mistake", ADMIN, "/api/mcp/preview", &json!({ "filter": "a =" })),
        post("mcp preview: of a span", ADMIN, "/api/mcp/preview", &json!({ "signal": "traces", "trace": "«trace:logs»", "profileId": "«id:profile»" })),
        post("mcp preview: of a span, strict", ADMIN, "/api/mcp/preview", &json!({ "signal": "traces", "trace": "«trace:logs»", "mode": "strict" })),
        post("mcp secret: another", ADMIN, "/api/mcp/secret/rotate", &json!({})),
        get("mcp settings: usage of a week", ADMIN, q("/api/mcp/tools/usage", &[])),
    ]
}
