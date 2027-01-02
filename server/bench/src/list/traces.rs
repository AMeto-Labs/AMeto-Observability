//! The trace endpoints and TraceQL.

use serde_json::json;

use super::Window;
use crate::scene::Scene;
use crate::step::{ADMIN, Step, VIEWER, Who, get, post, q};

const READS: Who = Who::Key("key:read-traces");

const SELECTORS: &[&str] = &[
    "{}",
    "{ service = \"shop-api\" }",
    "{ service = \"SHOP-API\" && status = error }",
    "{ status = ok }",
    "{ status != unset && kind = server }",
    "{ kind = consumer }",
    "{ duration > 4s }",
    "{ duration >= 80us && duration <= 80us }",
    "{ duration = 80000 }",
    "{ duration < 0.5ms }",
    "{ duration > 1m }",
    "{ name = \"charge\" }",
    "{ name = \"расчёт доставки\" }",
    "{ name =~ \".*orders.*\" }",
    "{ name =~ `GET /orders/\\{.*` }",
    "{ name !~ \".*orders.*\" && name > \"c\" }",
    "{ service < \"shop\" }",
    "{ nestedSetParent < 0 }",
    "{ nestedSetParent >= 0 && status = error }",
    "{ .http.route = \"/orders/{id}\" }",
    "{ .http.status_code = 500 }",
    "{ .http.response.status_code >= 400 }",
    "{ span.http.request.method = \"GET\" }",
    "{ .lines = 3 }",
    "{ .weight >= 10.5 && .weight < 12 }",
    "{ .weight = \"1.5\" }",
    "{ .cached = true }",
    "{ .amount = 9007199254740993 }",
    "{ .amount = 9007199254741000 }",
    "{ .amount = 9007199254741001 }",
    "{ .city != nil || .город = \"алматы\" }",
    "{ .lines = nil && kind = internal }",
    "{ .odd > 0 }",
    "{ !(.lines > 2) }",
    "{ (.lines = 1 || .lines = 2) && !(.cached = true) }",
    "{ .server.address =~ \"db-[0-9]\" }",
    "{ .enduser.id =~ \"user[13]@.*\" }",
    "{ event.exception.type = \"Shop.Orders.LockedException\" }",
    "{ event.exception.message =~ \".*is locked\" }",
    "{ event:name = \"message\" }",
    "{ event:name = nil && status = error }",
    "{ event:name = nil && status = ok }",
    "{ event.exception.type != nil }",
    "{ statusMessage =~ \".*занято.*\" }",
    "{ .x = -3 }",
    // Refused.
    "{ status = eror }",
    "{ status > error }",
    "{ kind = abc }",
    "{ duration > -1ms }",
    "{ .x = 1.2.3 }",
    "{ .x = - 3 }",
    "{ name =~ \"(\" }",
    "{ name =~ \"\\d+\" }",
    "{ nestedSetParent = 4 }",
    "{ .a = 1 } | count() > 2",
    "{ .x = −3 }",
    "{ name =~ \"(?=a)\" }",
    "service = \"x\"",
    "",
];

pub fn reading(scene: &Scene, w: &Window) -> Vec<Step> {
    let traces = scene.traces();
    let range = [("from", w.from.as_str()), ("to", w.to.as_str())];
    let list = |more: &[(&'static str, &'static str)]| {
        q("/api/traces", &range.iter().copied().chain(more.iter().copied()).collect::<Vec<_>>())
    };
    let mut all = Vec::new();

    for (name, more) in [
        ("the newest", vec![("limit", "25")]),
        ("all", vec![("limit", "1000")]),
        ("of a service", vec![("service", "billing-api"), ("limit", "20")]),
        ("by a part of a name", vec![("name", "ORDERS"), ("limit", "20")]),
        ("with an error", vec![("status", "Error")]),
        ("unset", vec![("status", "unset"), ("limit", "10")]),
        ("slow", vec![("minDurationMs", "4000"), ("maxDurationMs", "4700.5")]),
        ("of no time at all", vec![("maxDurationMs", "0.08")]),
        ("by a class of HTTP", vec![("httpStatus", "5xx")]),
        ("by a status of HTTP", vec![("httpStatus", "200"), ("limit", "10")]),
        ("by an attribute", vec![("tag", "db.system=postgresql"), ("limit", "10")]),
        ("a status nobody knows", vec![("status", "bad")]),
        ("a bound that is no number", vec![("minDurationMs", "long")]),
        ("a minimum above the maximum", vec![("minDurationMs", "5"), ("maxDurationMs", "2")]),
        ("a status of HTTP nobody knows", vec![("httpStatus", "50O")]),
    ] {
        all.push(get(format!("traces: {name}"), ADMIN, list(&more)));
    }
    all.extend([
        get("traces: as a stream", VIEWER, q("/api/traces/stream", &[("from", &w.part_from), ("to", &w.part_to), ("max", "50")])),
        get(
            "traces: a stream of errors",
            READS,
            q("/api/traces/stream", &[("from", &w.from), ("to", &w.to), ("status", "Error"), ("max", "10")]),
        ),
        get("traces: a stream that is refused", ADMIN, q("/api/traces/stream", &[("status", "bad")])),
        get(
            "traces: the last hour, out of the write-ahead log",
            ADMIN,
            q("/api/traces", &[("from", &w.last_from), ("to", &w.to), ("limit", "100")]),
        ),
        get(
            "traces: an empty window",
            ADMIN,
            q("/api/traces", &[("from", "2020-01-01T00:00:00Z"), ("to", "2020-01-02T00:00:00Z")]),
        ),
        get(
            "traces: stats",
            ADMIN,
            q("/api/traces/stats", &[("from", &w.from), ("to", &w.to), ("buckets", "12"), ("store", "true")]),
        ),
        get("traces: stats of a part", READS, q("/api/traces/stats", &[("from", &w.part_from), ("to", &w.part_to)])),
        get(
            "traces: stats of nothing",
            ADMIN,
            q("/api/traces/stats", &[("from", "2020-01-01T00:00:00Z"), ("to", "2020-01-02T00:00:00Z"), ("buckets", "3")]),
        ),
        get("traces: latency", ADMIN, q("/api/traces/latency", &range)),
        get(
            "traces: latency of a service",
            ADMIN,
            q("/api/traces/latency", &[("from", &w.part_from), ("to", &w.part_to), ("service", "shop-api")]),
        ),
        get("traces: service graph", VIEWER, q("/api/traces/service-graph", &range)),
        get(
            "traces: service graph of a part",
            ADMIN,
            q("/api/traces/service-graph", &[("from", &w.part_from), ("to", &w.part_to)]),
        ),
    ]);
    for ql in SELECTORS {
        all.push(post(
            format!("traceql: {ql}"),
            ADMIN,
            "/api/traces/query",
            &json!({ "query": ql, "from": w.from, "to": w.to, "limit": 15 }),
        ));
    }
    for ql in ["{ status = error }", "{ duration > 4500ms }", "{ status = eror }"] {
        all.push(get(
            format!("traceql, as a stream: {ql}"),
            VIEWER,
            q("/api/traces/query/stream", &[("ql", ql), ("from", &w.from), ("to", &w.to), ("max", "20")]),
        ));
    }

    // One trace of every shape: one span, several services, an exception, events, links, a lost parent, two roots, very many
    // spans, one that is in the files and one that is in the write-ahead log.
    let last = traces.len() - 1;
    for (name, i) in [
        ("one span", 0),
        ("a few services", 15),
        ("an exception", 13),
        ("events", 5),
        ("links", 3),
        ("a lost root", 7),
        ("two roots", 8),
        ("many spans", 30),
        ("the last one", last),
    ] {
        let id = &traces[i].id;
        all.push(get(format!("trace: {name}"), ADMIN, format!("/api/traces/{id}")));
        all.push(get(format!("flame graph: {name}"), ADMIN, format!("/api/traces/{id}/flamegraph")));
        let span = &traces[i].spans[traces[i].spans.len() - 1].id;
        all.push(get(format!("events of the last span: {name}"), READS, format!("/api/traces/{id}/spans/{span}/events")));
    }
    let root = &traces[3].spans[0].id;
    all.extend([
        get("events of a span with a link", ADMIN, format!("/api/traces/{}/spans/{root}/events", traces[3].id)),
        get("compare", ADMIN, format!("/api/traces/compare?a={}&b={}", traces[4].id, traces[13].id)),
        get("compare with nothing", ADMIN, format!("/api/traces/compare?a={}&b={}", traces[4].id, "0".repeat(31) + "1")),
        get("compare what is no trace", ADMIN, "/api/traces/compare?a=1&b=2"),
        get("trace: not there", ADMIN, format!("/api/traces/{}", "ab".repeat(16))),
        get("flame graph: not there", ADMIN, format!("/api/traces/{}/flamegraph", "ab".repeat(16))),
        get("trace: in capitals", ADMIN, format!("/api/traces/{}", traces[2].id.to_uppercase())),
        get("trace: no id", ADMIN, "/api/traces/xyz"),
        get("events of a span that is not there", ADMIN, format!("/api/traces/{}/spans/00000000000000aa/events", traces[2].id)),
    ]);
    all
}
