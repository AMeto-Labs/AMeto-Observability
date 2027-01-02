//! The metric endpoints and expressions.

use serde_json::{Value, json};

use super::Window;
use crate::step::{ADMIN, Step, VIEWER, Who, get, post, q};

const NAMES: [&str; 8] = [
    "http.server.requests",
    "http.server.duration",
    "process.cpu.usage",
    "queue.depth",
    "cache.hits",
    "odd.values",
    "job.duration",
    "gc.pause",
];

pub fn reading(w: &Window) -> Vec<Step> {
    let reads = Who::Key("key:read-metrics");
    let range = [("from", w.from.as_str()), ("to", w.to.as_str())];
    let with = |more: &[(&'static str, &'static str)]| -> Vec<(&str, &str)> {
        range.iter().copied().chain(more.iter().copied()).collect()
    };
    let mut all = vec![
        get("metrics: names", ADMIN, "/api/metrics/names"),
        get("metrics: names with a beginning", reads, "/api/metrics/names?prefix=http"),
        get("metrics: catalog", VIEWER, "/api/metrics/catalog"),
        get("metrics: catalog, searched", ADMIN, "/api/metrics/catalog?search=QUEUE"),
        get("metrics: stats", ADMIN, q("/api/metrics/stats", &with(&[("bucket", "3600")]))),
        get("metrics: stats as the server likes", ADMIN, q("/api/metrics/stats", &range)),
        get("metrics: stats the wrong way round", ADMIN, q("/api/metrics/stats", &[("from", &w.to), ("to", &w.from)])),
        get("metrics: stats of no time", ADMIN, "/api/metrics/stats?from=never"),
        get("metrics: no such metric", ADMIN, q("/api/metrics/no.such", &range)),
        get("metrics: labels of no metric", ADMIN, "/api/metrics/no.such/labels"),
        get("metrics: heatmap of no metric", ADMIN, q("/api/metrics/no.such/heatmap", &range)),
        get("metrics: values of a label", ADMIN, "/api/metrics/http.server.requests/labels/http.route/values"),
        get(
            "metrics: values of a label in Cyrillic",
            ADMIN,
            "/api/metrics/odd.values/labels/%D0%BC%D0%B5%D1%81%D1%82%D0%BE/values",
        ),
        get("metrics: values of no label", ADMIN, "/api/metrics/http.server.requests/labels/nothing/values"),
        get("metrics: heatmap", reads, q("/api/metrics/http.server.duration/heatmap", &with(&[("step", "10m")]))),
        get(
            "metrics: heatmap of one service",
            ADMIN,
            q(
                "/api/metrics/http.server.duration/heatmap",
                &with(&[("step", "1h"), ("filters", "service.name:shop-api,http.route:/cart")]),
            ),
        ),
        get("metrics: heatmap of a gauge", ADMIN, q("/api/metrics/process.cpu.usage/heatmap", &with(&[("step", "30m")]))),
        get("metrics: exemplars", ADMIN, q("/api/metrics/http.server.duration/exemplars", &with(&[("limit", "20")]))),
        get(
            "metrics: exemplars of a service",
            ADMIN,
            q("/api/metrics/http.server.duration/exemplars", &with(&[("filters", "service.name:shop-web"), ("limit", "3")])),
        ),
    ];
    for name in NAMES {
        all.push(get(
            format!("metrics: {name}, every point"),
            ADMIN,
            q(&format!("/api/metrics/{name}"), &[("from", &w.part_from), ("to", &w.part_to)]),
        ));
        all.push(get(format!("metrics: {name}, in steps"), ADMIN, q(&format!("/api/metrics/{name}"), &with(&[("step", "15m")]))));
        all.push(get(format!("metrics: labels of {name}"), VIEWER, format!("/api/metrics/{name}/labels")));
    }
    all.push(get(
        "metrics: the last hour, out of the write-ahead log",
        ADMIN,
        q("/api/metrics/http.server.requests", &[("from", &w.last_from), ("to", &w.to)]),
    ));

    // Every aggregation over every kind, whole and by a label.
    let query = |metric: &str, more: Value| {
        let mut body = json!({ "metric": metric, "from": w.from, "to": w.to, "step": "10m" });
        for (name, value) in more.as_object().expect("an object") {
            body[name] = value.clone();
        }
        body
    };
    for metric in &NAMES[..7] {
        for aggregation in ["none", "rate", "increase", "avg", "min", "max", "last", "sum"] {
            let body = query(metric, json!({ "aggregation": aggregation, "groupBy": [ "service.name" ] }));
            all.push(post(format!("metrics: {aggregation} of {metric}"), ADMIN, "/api/metrics/query", &body));
        }
    }
    for (name, body) in [
        (
            "p95 by route",
            query("http.server.duration", json!({ "aggregation": "quantile", "quantile": 0.95, "groupBy": [ "http.route" ] })),
        ),
        ("p50 of all", query("http.server.duration", json!({ "aggregation": "quantile", "quantile": 0.5 }))),
        (
            "p99.9, filtered",
            query(
                "http.server.duration",
                json!({ "aggregation": "QUANTILE", "quantile": 0.999, "filters": { "http.route": "/cart" } }),
            ),
        ),
        ("a quantile of a gauge", query("process.cpu.usage", json!({ "aggregation": "quantile", "quantile": 0.9 }))),
        (
            "two values of a label",
            query(
                "http.server.requests",
                json!({ "aggregation": "rate", "filters": { "http.response.status_code": "500|503" }, "groupBy": [ "http.response.status_code" ] }),
            ),
        ),
        (
            "the three largest",
            query(
                "http.server.requests",
                json!({ "aggregation": "increase", "groupBy": [ "http.route", "http.response.status_code" ], "topk": 3 }),
            ),
        ),
        ("by a label nobody has", query("http.server.requests", json!({ "aggregation": "sum", "groupBy": [ "nothing" ] }))),
        ("a name in capitals", query("HTTP.Server.Requests", json!({ "aggregation": "sum" }))),
        ("without a step", json!({ "metric": "queue.depth", "from": w.part_from, "to": w.part_to, "aggregation": "avg" })),
        ("a step in seconds", query("queue.depth", json!({ "aggregation": "max", "step": "900" }))),
        ("a step as a time", query("queue.depth", json!({ "aggregation": "max", "step": "00:30:00" }))),
        ("an aggregation nobody knows", query("queue.depth", json!({ "aggregation": "median" }))),
        ("an unknown name", query("no.such", json!({ "aggregation": "avg" }))),
        ("no metric", json!({ "aggregation": "avg" })),
    ] {
        all.push(post(format!("metrics: {name}"), ADMIN, "/api/metrics/query", &body));
    }
    let side = |filters: Value, aggregation: &str| {
        query("http.server.requests", json!({ "aggregation": aggregation, "filters": filters, "groupBy": [ "service.name" ] }))
    };
    for op in ["div", "add", "sub", "mul", "other"] {
        let body = json!({ "left": side(json!({ "http.response.status_code": "500" }), "rate"), "right": side(json!({}), "rate"), "op": op, "scale": 100, "name": "errors, %" });
        all.push(post(format!("metrics: expression, {op}"), VIEWER, "/api/metrics/expr", &body));
    }
    all.push(post("metrics: an expression over odd values", ADMIN, "/api/metrics/expr", &json!({ "left": query("odd.values", json!({ "aggregation": "last" })), "right": query("queue.depth", json!({ "aggregation": "last" })), "op": "div" })));
    all.push(post("metrics: half of an expression", ADMIN, "/api/metrics/expr", &json!({ "left": side(json!({}), "sum") })));
    all.push(Step::new(
        "metrics: a query that is no JSON",
        ADMIN,
        crate::step::What::Http(crate::http::Call::post("/api/metrics/query", "application/json", "{")),
    ));
    all
}
