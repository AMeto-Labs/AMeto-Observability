//! What is sent to a server while it is asked: every way in, the limits, the mistakes, the live tail.

use serde_json::{Value, json};

use crate::http::{Call, grpc_frame, gzip};
use crate::scene::Batch;
use crate::step::{ADMIN, Step, VIEWER, What, Who, get, q};
use crate::time::{HOUR, Instant, MINUTE, SECOND};
use crate::wire::{Val, array_header, map, msgpack, otlp_protobuf};

const WRITES: Who = Who::Key("key:write");

fn clef(events: &[Val]) -> Vec<u8> {
    let mut body = Vec::new();
    array_header(&mut body, events.len());
    events.iter().for_each(|event| msgpack(&mut body, event));
    body
}

fn event(at: Instant, text: &str) -> Val {
    map([
        ("@t", Val::from(at.iso())),
        ("@l", "Information".into()),
        ("@service", "bench-sent".into()),
        ("@mt", text.into()),
        ("N", 1i64.into()),
    ])
}

fn logs(at: Instant, text: &str) -> Value {
    json!({ "resourceLogs": [ { "resource": { "attributes": [ { "key": "service.name", "value": { "stringValue": "bench-sent" } } ] }, "scopeLogs": [ { "logRecords": [
        { "timeUnixNano": at.0.to_string(), "severityNumber": 9, "body": { "stringValue": text } } ] } ] } ] })
}

fn spans(at: Instant, id: &str) -> Value {
    json!({ "resourceSpans": [ { "resource": { "attributes": [ { "key": "service.name", "value": { "stringValue": "bench-sent" } } ] }, "scopeSpans": [ { "spans": [
        { "traceId": id, "spanId": "00000000000000a1", "name": "sent", "kind": 2, "startTimeUnixNano": at.0.to_string(), "endTimeUnixNano": at.plus(1_500_000).0.to_string() } ] } ] } ] })
}

fn points(at: Instant, value: Value) -> Value {
    json!({ "resourceMetrics": [ { "resource": { "attributes": [ { "key": "service.name", "value": { "stringValue": "bench-sent" } } ] }, "scopeMetrics": [ { "metrics": [
        { "name": "bench.sent", "unit": "1", "gauge": { "dataPoints": [ { "timeUnixNano": at.0.to_string(), "asDouble": value } ] } },
        { "name": "bench.lasted", "unit": "s", "histogram": { "aggregationTemporality": 1, "dataPoints": [
            { "startTimeUnixNano": at.plus(-MINUTE).0.to_string(), "timeUnixNano": at.0.to_string(), "count": "2", "sum": 0.75, "bucketCounts": [ "1", "1" ], "explicitBounds": [ 0.5 ],
              "attributes": [ { "key": "http.route", "value": { "stringValue": "/товары" } } ],
              "exemplars": [ { "timeUnixNano": at.0.to_string(), "asDouble": 0.625, "traceId": "000000000000000000000000000000c1", "spanId": "00000000000000a1",
                               "filteredAttributes": [ { "key": "user", "value": { "stringValue": "u1" } } ] } ] } ] } } ] } ] } ] })
}

pub fn sending(now: Instant) -> Vec<Step> {
    let at = now.plus(-20 * MINUTE);
    let native = |name: &str, who: Who, body: Vec<u8>| {
        Step::new(name, who, What::Http(Call::post("/api/events", "application/x-msgpack", body)))
    };
    let over_json = |name: &str, path: &str, body: &Value| Step::new(name, WRITES, What::Http(Call::json("POST", path, body)));
    let over_protobuf = |name: &str, path: &str, body: &Value| {
        Step::new(name, WRITES, What::Http(Call::post(path, "application/x-protobuf", otlp_protobuf(body))))
    };
    let over_grpc = |name: &str, who: Who, path: &'static str, body: Vec<u8>| {
        Step::new(name, who, What::Grpc { path, headers: vec![("content-type".into(), "application/grpc".into())], body })
    };
    const LOGS: &str = "/opentelemetry.proto.collector.logs.v1.LogsService/Export";
    const TRACES: &str = "/opentelemetry.proto.collector.trace.v1.TraceService/Export";
    const METRICS: &str = "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export";

    let three = clef(&[event(at, "first"), event(at.plus(SECOND), "second"), event(at.plus(2 * SECOND), "third")]);
    let mut broken = three.clone();
    broken.truncate(three.len() - 20);
    let mut all = vec![
        native("send: native", WRITES, three.clone()),
        native("send: native, without a key", Who::Nobody, three.clone()),
        native("send: native, with a key that reads", Who::Key("key:read-logs"), three.clone()),
        native("send: native, no list", WRITES, vec![0xc1]),
        native("send: native, cut short", WRITES, broken),
        native("send: native, nothing", WRITES, Vec::new()),
        native("send: native, a list of nothing", WRITES, clef(&[])),
        native(
            "send: native, a service that is a number",
            WRITES,
            clef(&[event(at.plus(3 * SECOND), "before"), map([("@service", 5i64.into()), ("@mt", "x".into())])]),
        ),
        native(
            "send: native, the server's own service",
            WRITES,
            clef(&[map([("@t", Val::from(at.iso())), ("@service", "Ameto-MCP".into()), ("@mt", "claimed".into())])]),
        ),
        native(
            "send: native, a time that is none",
            WRITES,
            clef(&[map([("@t", "soon".into()), ("@service", "bench-late".into()), ("@mt", "no time".into())])]),
        ),
        native(
            "send: native, an event over the limit",
            WRITES,
            clef(&[map([
                ("@t", Val::from(at.iso())),
                ("@service", "bench-large".into()),
                ("@mt", "large".into()),
                ("Large", "x".repeat(1_500_000).into()),
            ])]),
        ),
        native(
            "send: native, a property over its limit",
            WRITES,
            clef(&[map([
                ("@t", Val::from(at.iso())),
                ("@service", "bench-large".into()),
                ("@mt", "a large property".into()),
                ("Large", "ж".repeat(50_000).into()),
                ("Small", 1i64.into()),
            ])]),
        ),
        native(
            "send: native, a service under its other name",
            WRITES,
            clef(&[
                map([
                    ("@t", Val::from(at.plus(6 * SECOND).iso())),
                    ("service.name", "bench-sent".into()),
                    ("@mt", "other name".into()),
                ]),
                map([
                    ("@t", Val::from(at.plus(7 * SECOND).iso())),
                    ("service.name", "nobody".into()),
                    ("@service", "bench-sent".into()),
                    ("@mt", "both names".into()),
                ]),
            ]),
        ),
        native("send: native, over the limit of a request", WRITES, vec![0x91; 4 * 1024 * 1024 + 10]),
        Step::new(
            "send: native, the key in the address",
            Who::Nobody,
            What::Http(Call::post(
                "/api/events?apiKey=bench-key-writes-logs-00000000001",
                "application/x-msgpack",
                clef(&[event(at.plus(4 * SECOND), "by address")]),
            )),
        ),
        Step::new(
            "send: native, the key in Authorization",
            Who::Nobody,
            What::Http(
                Call::post("/api/events", "application/x-msgpack", clef(&[event(at.plus(5 * SECOND), "by header")]))
                    .header("Authorization", "apikey bench-key-writes-logs-00000000001"),
            ),
        ),
        Step::new("send: native, as JSON", WRITES, What::Http(Call::json("POST", "/api/events", &json!([ { "@mt": "a" } ])))),
    ];
    for (signal, path, old, body) in [
        ("logs", "/v1/logs", "/otlp/v1/logs", logs(at.plus(10 * SECOND), "over OTLP")),
        ("traces", "/v1/traces", "/otlp/v1/traces", spans(at, "000000000000000000000000000000c1")),
        ("metrics", "/v1/metrics", "/otlp/v1/metrics", points(at, json!(1.5))),
    ] {
        all.extend([
            over_json(&format!("send: {signal}, JSON"), path, &body),
            over_protobuf(&format!("send: {signal}, protobuf"), path, &body),
            over_json(&format!("send: {signal}, at the old address"), old, &body),
            Step::new(
                format!("send: {signal}, gzip"),
                WRITES,
                What::Http(
                    Call::post(path, "application/x-protobuf", gzip(&otlp_protobuf(&body))).header("Content-Encoding", "gzip"),
                ),
            ),
            Step::new(
                format!("send: {signal}, gzip that is none"),
                WRITES,
                What::Http(Call::post(path, "application/x-protobuf", "no gzip").header("Content-Encoding", "gzip")),
            ),
            Step::new(
                format!("send: {signal}, a coding nobody knows"),
                WRITES,
                What::Http(Call::json("POST", path, &body).header("Content-Encoding", "br")),
            ),
            Step::new(
                format!("send: {signal}, a coding nobody knows, protobuf"),
                WRITES,
                What::Http(Call::post(path, "application/x-protobuf", otlp_protobuf(&body)).header("Content-Encoding", "zstd")),
            ),
            Step::new(
                format!("send: {signal}, no JSON"),
                WRITES,
                What::Http(Call::post(path, "application/json", "{\"resource")),
            ),
            Step::new(format!("send: {signal}, a list"), WRITES, What::Http(Call::post(path, "application/json", "[]"))),
            Step::new(
                format!("send: {signal}, no protobuf"),
                WRITES,
                What::Http(Call::post(path, "application/x-protobuf", vec![0x0a, 0xff, 0xff, 0x01])),
            ),
            Step::new(format!("send: {signal}, nothing"), WRITES, What::Http(Call::post(path, "application/x-protobuf", ""))),
            Step::new(format!("send: {signal}, without a key"), Who::Nobody, What::Http(Call::json("POST", path, &body))),
            Step::new(
                format!("send: {signal}, over the limit"),
                WRITES,
                What::Http(Call::post(path, "application/x-protobuf", vec![0; 8 * 1024 * 1024 + 1])),
            ),
            Step::new(
                format!("send: {signal}, over the limit once inflated"),
                WRITES,
                What::Http(
                    Call::post(path, "application/x-protobuf", gzip(&vec![0; 9 * 1024 * 1024]))
                        .header("Content-Encoding", "gzip"),
                ),
            ),
        ]);
    }
    all.extend([
        over_json("send: metrics, a value that is no number", "/v1/metrics", &points(at, json!("NaN"))),
        over_json("send: metrics, two days ahead", "/v1/metrics", &points(now.plus(48 * HOUR), json!(1.0))),
        over_json(
            "send: traces, a clock an hour and a half ahead",
            "/v1/traces",
            &spans(now.plus(90 * MINUTE), "000000000000000000000000000000c2"),
        ),
        over_grpc("grpc: logs", WRITES, LOGS, grpc_frame(&otlp_protobuf(&logs(at.plus(11 * SECOND), "over gRPC")), false)),
        over_grpc(
            "grpc: traces",
            WRITES,
            TRACES,
            grpc_frame(&otlp_protobuf(&spans(at, "000000000000000000000000000000c3")), false),
        ),
        over_grpc("grpc: metrics", WRITES, METRICS, grpc_frame(&otlp_protobuf(&points(at.plus(SECOND), json!(2.5))), false)),
        over_grpc(
            "grpc: compressed",
            WRITES,
            LOGS,
            grpc_frame(&gzip(&otlp_protobuf(&logs(at.plus(12 * SECOND), "over gRPC, gzip"))), true),
        )
        .header("grpc-encoding", "gzip"),
        over_grpc("grpc: a coding nobody knows", WRITES, LOGS, grpc_frame(b"x", true)).header("grpc-encoding", "br"),
        over_grpc("grpc: without a key", Who::Nobody, LOGS, grpc_frame(b"", false)),
        over_grpc("grpc: a frame cut short", WRITES, LOGS, vec![0, 0, 0, 0, 9, 1]),
        over_grpc("grpc: no protobuf", WRITES, METRICS, grpc_frame(&[0x0a, 0xff, 0xff, 0x01], false)),
        over_grpc(
            "grpc: a method nobody knows",
            WRITES,
            "/opentelemetry.proto.collector.logs.v1.LogsService/Other",
            grpc_frame(b"", false),
        ),
        Step::new(
            "grpc: no gRPC at all",
            WRITES,
            What::Grpc { path: LOGS, headers: vec![("content-type".into(), "application/json".into())], body: b"{}".to_vec() },
        ),
    ]);

    // What was taken in.
    let from = at.plus(-MINUTE).iso();
    let to = at.plus(MINUTE).iso();
    let window = [("from", from.as_str()), ("to", to.as_str())];
    // An event with no time of its own gets that of its coming.
    let came = (now.plus(-HOUR).iso(), now.plus(HOUR).iso());
    let named = |filter: &'static str| q("/api/events", &[window[0], window[1], ("filter", filter), ("dir", "forward")]);
    all.extend([
        get("sent: native and OTLP", ADMIN, named("@service = 'bench-sent'")),
        get("sent: claimed", ADMIN, named("@service like 'ingested:%'")),
        get("sent: over the limit", ADMIN, named("@service = 'bench-large'")),
        get(
            "sent: a time that is none",
            ADMIN,
            q(
                "/api/events/aggregate",
                &[("filter", "select count(*) where @service = 'bench-late' group by @mt"), ("from", &came.0), ("to", &came.1)],
            ),
        ),
        get("sent: names of properties", ADMIN, "/api/events/props"),
        get("sent: services", ADMIN, "/api/events/services"),
        get("sent: services of a day", ADMIN, "/api/events/services?days=1"),
        get("sent: fields", ADMIN, "/api/query/fields"),
        get("sent: fields of spans", ADMIN, "/api/query/fields?source=spans"),
        get("sent: groups", ADMIN, q("/api/events/groups", &[("from", &came.0), ("to", &to)])),
        get("sent: the trace", ADMIN, "/api/traces/000000000000000000000000000000c1"),
        get("sent: the trace over gRPC", ADMIN, "/api/traces/000000000000000000000000000000c3"),
        get("sent: the points", ADMIN, q("/api/metrics/bench.sent", &window)),
        // They are kept in memory alone.
        get("sent: the exemplars", ADMIN, q("/api/metrics/bench.lasted/exemplars", &window)),
        get(
            "sent: the exemplars of a service, one",
            ADMIN,
            q(
                "/api/metrics/bench.lasted/exemplars",
                &[window[0], window[1], ("filters", "service.name:bench-sent"), ("limit", "1")],
            ),
        ),
        Step::new(
            "live: a tail",
            VIEWER,
            What::Live {
                call: Call::get(q("/api/events/live", &[("filter", "@service = 'bench-live' and N > 0")])),
                send: live(now),
                until: "the last one",
            },
        ),
        Step::new(
            "live: a question inside",
            VIEWER,
            What::Live {
                call: Call::get(q("/api/events/live", &[("filter", "@tr in (select @tr)")])),
                send: live(now.plus(HOUR)),
                until: "}",
            },
        ),
        Step::new(
            "live: a tail from a moment, of two levels",
            VIEWER,
            What::Live {
                call: Call::get(q("/api/events/live", &[("from", &now.plus(2 * HOUR).iso()), ("levels", "Warning,Error")])),
                send: live(now.plus(2 * HOUR)),
                until: "the last one",
            },
        ),
        get("live: from no time", VIEWER, "/api/events/live?from=never"),
        get("live: a mistake", VIEWER, q("/api/events/live", &[("filter", "a =")])),
    ]);
    all
}

/// Three events for the tail, of which its filter takes two. Their time is a minute ahead of the run's beginning: a tail shows
/// what is newer than the moment it was opened at.
fn live(now: Instant) -> Batch {
    let at = now.plus(10 * MINUTE);
    let event = |i: i64, n: i64, text: &str| {
        map([
            ("@t", Val::from(at.plus(i * SECOND).iso())),
            ("@l", (if n == 1 { "Information" } else { "Warning" }).into()),
            ("@service", "bench-live".into()),
            ("@mt", text.into()),
            ("N", n.into()),
        ])
    };
    let body = clef(&[event(0, 1, "the first one"), event(1, 0, "not this one"), event(2, 2, "the last one")]);
    Batch { path: "/api/events", grpc: None, content_type: "application/x-msgpack", gzip: false, body, plain: None, rows: 3 }
}
