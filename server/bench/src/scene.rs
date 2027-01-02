//! What the bench sends: six hours of a made-up shop, the same on every run.
//!
//! Every batch is a function of the start of the six hours and a seed. Each kind of value the server stores is in here at least
//! once: whole numbers past 2^53, NaN, -0, text in other alphabets, maps with odd keys, bytes, deep nesting, exceptions of both
//! shapes, spans with events and links, metrics of every kind. All the names are invented.

use serde_json::{Value, json};

use crate::http::{grpc_frame, gzip};
use crate::rng::Rng;
use crate::time::{HOUR, Instant, MINUTE, SECOND};
use crate::wire::{Val, array_header, hex, map, msgpack, otlp_protobuf};

/// The start of the data of the directories that are kept: a day no window "until now" reaches any more.
pub const KEPT_START: Instant = Instant(1_793_577_600 * SECOND); // 2026-11-02T00:00:00Z

/// The time the data covers.
pub const SPAN: i64 = 6 * HOUR;
/// What comes after this is sent last, before the server is killed: it is in the logs on disk and in no other file.
pub const LAST_PART: i64 = 5 * HOUR;

pub const SERVICES: [&str; 6] = ["shop-api", "shop-web", "orders-worker", "billing-api", "stock-api", "доставка-api"];

/// One request of telemetry.
#[derive(Clone, Debug)]
pub struct Batch {
    pub path: &'static str,
    /// The call it is over gRPC, where the server listens to that; else it goes to `path`.
    pub grpc: Option<&'static str>,
    pub content_type: &'static str,
    pub gzip: bool,
    pub body: Vec<u8>,
    /// The same request as plain protobuf, for a release that does not take it as it is.
    pub plain: Option<Vec<u8>>,
    /// Events, spans or points in it.
    pub rows: usize,
}

impl Batch {
    /// The body as it goes over HTTP.
    pub fn http_body(&self) -> Vec<u8> {
        if self.gzip { gzip(&self.body) } else { self.body.clone() }
    }

    pub fn grpc_body(&self) -> Vec<u8> {
        if self.gzip { grpc_frame(&gzip(&self.body), true) } else { grpc_frame(&self.body, false) }
    }
}

/// The two parts a directory is made in: what the server writes to its files, and what stays in its logs.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Part {
    Files,
    Logs,
}

/// The six hours, `scale` times as dense.
pub struct Scene {
    pub start: Instant,
    pub scale: usize,
}

impl Scene {
    pub fn batches(&self, part: Part) -> Vec<Batch> {
        let mut all = self.clef(part);
        all.extend(self.otlp(part));
        all
    }

    fn within(&self, part: Part, at: Instant) -> bool {
        (at.0 - self.start.0 < LAST_PART) == (part == Part::Files)
    }

    // ── Logs as Serilog sends them ──────────────────────────────────────────────────────────────────────────────────────────

    fn clef(&self, part: Part) -> Vec<Batch> {
        let count = 1200 * self.scale;
        let step = SPAN / count as i64;
        let mut rng = Rng::new(11);
        let mut events = Vec::new();
        for i in 0..count {
            // Every fortieth event has the time of the one before it: their order is then by their ids.
            let slot = if i % 40 == 39 { i - 1 } else { i };
            let at = self.start.plus(slot as i64 * step + 1_234_500);
            let event = clef_event(i, at, &mut rng);
            if self.within(part, at) {
                events.push(event);
            }
        }
        events
            .chunks(150)
            .map(|chunk| {
                let mut body = Vec::new();
                array_header(&mut body, chunk.len());
                chunk.iter().for_each(|event| msgpack(&mut body, event));
                Batch {
                    path: "/api/events",
                    grpc: None,
                    content_type: "application/x-msgpack",
                    gzip: false,
                    body,
                    plain: None,
                    rows: chunk.len(),
                }
            })
            .collect()
    }

    // ── OTLP ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// The same batch goes by turns as protobuf, as gzipped protobuf, as JSON, and over gRPC.
    fn otlp(&self, part: Part) -> Vec<Batch> {
        let mut all = Vec::new();
        let traces = self.traces();
        for (i, request) in self.otlp_logs(part, &traces).into_iter().enumerate() {
            all.push(otlp_batch(i, "/v1/logs", "/opentelemetry.proto.collector.logs.v1.LogsService/Export", request));
        }
        for (i, request) in self.otlp_spans(part, &traces).into_iter().enumerate() {
            all.push(otlp_batch(i, "/v1/traces", "/opentelemetry.proto.collector.trace.v1.TraceService/Export", request));
        }
        for (tick, request) in self.otlp_metrics(part, &traces) {
            all.push(otlp_batch(tick, "/v1/metrics", "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export", request));
        }
        all
    }

    fn otlp_logs(&self, part: Part, traces: &[Trace]) -> Vec<(Value, usize)> {
        let count = 700 * self.scale;
        let step = SPAN / count as i64;
        let mut rng = Rng::new(12);
        let mut by_service: Vec<Vec<Value>> = vec![Vec::new(); SERVICES.len()];
        for i in 0..count {
            let at = self.start.plus(i as i64 * step + 7_000_100);
            // A record belongs to a span of its service where there is one at that time.
            let trace = &traces[i * traces.len() / count];
            let span = &trace.spans[i % trace.spans.len()];
            let record = log_record(i, at, (i % 3 != 0).then_some((trace, span)), &mut rng);
            let service = if i % 3 == 0 { i / 3 % SERVICES.len() } else { span.service };
            if self.within(part, at) {
                by_service[service].push(record);
            }
        }
        let mut requests = Vec::new();
        for (service, records) in by_service.into_iter().enumerate() {
            for chunk in records.chunks(60) {
                let request = json!({ "resourceLogs": [ {
                    "resource": resource(service),
                    "scopeLogs": [ { "scope": { "name": "Shop.Logging", "version": "1.2.0" }, "logRecords": chunk } ],
                } ] });
                requests.push((request, chunk.len()));
            }
        }
        requests
    }

    fn otlp_spans(&self, part: Part, traces: &[Trace]) -> Vec<(Value, usize)> {
        let mut requests = Vec::new();
        for chunk in traces.chunks(12) {
            let mut by_service: Vec<Vec<Value>> = vec![Vec::new(); SERVICES.len()];
            let mut rows = 0;
            for trace in chunk.iter().filter(|t| self.within(part, t.start)) {
                for span in &trace.spans {
                    by_service[span.service].push(span.json(&trace.id));
                    rows += 1;
                }
            }
            if rows == 0 {
                continue;
            }
            let resources: Vec<Value> = by_service
                .into_iter()
                .enumerate()
                .filter(|(_, spans)| !spans.is_empty())
                .map(|(service, spans)| {
                    json!({ "resource": resource(service), "scopeSpans": [ { "scope": { "name": "Shop.Tracing" }, "spans": spans } ] })
                })
                .collect();
            requests.push((json!({ "resourceSpans": resources }), rows));
        }
        requests
    }

    /// The traces, by the time of their start.
    pub fn traces(&self) -> Vec<Trace> {
        let count = 180 * self.scale;
        let step = SPAN / count as i64;
        let mut rng = Rng::new(13);
        (0..count).map(|i| trace(i, self.start.plus(i as i64 * step + 31_000_000), &mut rng)).collect()
    }

    /// The exports of each tick, with its number. The server reads no `"NaN"` in the JSON of a metric, so the ticks that go as
    /// JSON are those with an odd value JSON has a number for.
    fn otlp_metrics(&self, part: Part, traces: &[Trace]) -> Vec<(usize, (Value, usize))> {
        let ticks = 180 * self.scale;
        let step = SPAN / ticks as i64;
        let mut rng = Rng::new(14);
        let mut state = MetricState::new();
        let mut requests = Vec::new();
        for tick in 0..ticks {
            let at = self.start.plus(tick as i64 * step + 5_000_000);
            let trace = &traces[tick * traces.len() / ticks];
            let (resources, rows) = state.export(tick, self.start, at, trace, &mut rng);
            if self.within(part, at) {
                requests.push((tick, (json!({ "resourceMetrics": resources }), rows)));
            }
        }
        requests
    }
}

fn otlp_batch(i: usize, path: &'static str, method: &'static str, (request, rows): (Value, usize)) -> Batch {
    if i % 4 == 2 {
        return Batch {
            path,
            grpc: None,
            content_type: "application/json",
            gzip: i % 8 == 6,
            body: request.to_string().into_bytes(),
            plain: Some(otlp_protobuf(&request)),
            rows,
        };
    }
    let gzip = i % 4 == 1 || i % 8 == 7;
    let body = otlp_protobuf(&request);
    Batch {
        path,
        grpc: (i % 4 == 3).then_some(method),
        content_type: "application/x-protobuf",
        gzip,
        plain: gzip.then(|| body.clone()),
        body,
        rows,
    }
}

// ── One event of Serilog ────────────────────────────────────────────────────────────────────────────────────────────────────

const LEVELS: [&str; 6] = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];
const PATHS: [&str; 5] = ["/orders", "/orders/17/lines", "/cart", "/товары/чай", "/search?q=a%20b"];

fn clef_event(i: usize, at: Instant, rng: &mut Rng) -> Val {
    let level = match i % 20 {
        0 => 0,
        1..=3 => 1,
        4..=14 => 2,
        15..=16 => 3,
        17..=18 => 4,
        _ => 5,
    };
    let mut event = vec![("@t", Val::from(at.iso()))];
    // An event with no level has one by default, and the field is not there to be sent.
    if i % 25 != 7 {
        event.push(("@l", LEVELS[level].into()));
    }
    if i % 30 != 11 {
        event.push(("@service", SERVICES[i % SERVICES.len()].into()));
    }
    if i % 9 == 4 {
        event.push(("@tr", hex(&Rng::new(i as u64).bytes(16)).into()));
        event.push(("@sp", hex(&Rng::new(i as u64 + 1).bytes(8)).into()));
    }
    let (template, properties) = clef_body(i, at, rng);
    event.push(("@mt", template.into()));
    event.extend(properties);
    if level >= 4 {
        event.push(("@x", clef_exception(i)));
    }
    Val::Map(event.into_iter().map(|(k, v)| (Val::from(k), v)).collect())
}

fn clef_exception(i: usize) -> Val {
    let stack = |depth: usize| {
        (0..depth)
            .map(|n| format!("   at Shop.Orders.Step{n}.Run(Order order) in /src/Orders/Step{n}.cs:line {}", 10 + n * 7))
            .collect::<Vec<_>>()
            .join("\n")
    };
    match i % 3 {
        0 => Val::from(format!("System.InvalidOperationException: The order {i} is closed\n{}", stack(4))),
        1 => map([
            ("type", "System.TimeoutException".into()),
            ("msg", format!("No answer from stock in {} ms", 100 + i).into()),
            ("stk", stack(6).into()),
            (
                "inner",
                map([
                    ("type", "System.IO.IOException".into()),
                    ("msg", "Соединение разорвано".into()),
                    ("stk", stack(2).into()),
                    ("inner", map([("type", "System.Net.Sockets.SocketException".into()), ("msg", "10054".into())])),
                ]),
            ),
        ]),
        _ => map([("type", "Shop.Payments.DeclinedException".into()), ("msg", "declined".into())]),
    }
}

fn clef_body(i: usize, at: Instant, rng: &mut Rng) -> (&'static str, Vec<(&'static str, Val)>) {
    let n = i as i64;
    match i % 12 {
        0 | 6 => (
            "Request {Method} {Path} answered {StatusCode} in {Elapsed} ms",
            vec![
                ("Method", (*rng.pick(&["GET", "POST", "PUT"])).into()),
                ("Path", (*rng.pick(&PATHS)).into()),
                ("StatusCode", (*rng.pick(&[200i64, 200, 201, 404, 500])).into()),
                ("Elapsed", ((rng.unit() * 900_000.0).round() / 1000.0).into()),
                ("RequestId", format!("0HN{:05X}:{:08}", i, i % 7).into()),
                ("http.request.method", "GET".into()),
                ("Headers", map([("Api-Key-Id", format!("k-{}", i % 4).into()), ("X-Forwarded-For", "10.0.0.7".into())])),
            ],
        ),
        1 => (
            "Order {OrderId} of user {UserId} has {Count} lines",
            vec![
                ("OrderId", (9_007_199_254_740_992 + n).into()),
                ("UserId", (n % 50).into()),
                ("Count", 2i64.into()),
                (
                    "Order",
                    map([
                        ("Amount", (n as f64 * 1.25).into()),
                        ("Currency", "EUR".into()),
                        (
                            "Lines",
                            Val::Arr(vec![
                                map([("Sku", format!("A-{}", i % 5).into()), ("Qty", (n % 3 + 1).into())]),
                                map([("Sku", "B-2".into()), ("Qty", 1i64.into()), ("Discount", 0.1.into())]),
                            ]),
                        ),
                    ]),
                ),
                ("Tags", Val::Arr(vec!["new".into(), format!("t{}", i % 3).into(), Val::Nil])),
            ],
        ),
        2 => (
            "Числа: {Ratio} {Delta}",
            vec![
                ("Ratio", Val::F64([0.1 + 0.2, f64::NAN, f64::INFINITY, f64::NEG_INFINITY, 1e20, 5e-324][i / 12 % 6])),
                ("Delta", Val::F64([-0.0, 0.0, 1e-7, 123_456_789.125, 1.797_693_134_862_315_7e308, 1e16][i / 12 % 6])),
                ("Big", Val::Int([9_007_199_254_740_993, i64::MIN, i64::MAX, -1, 0, 1_234_567_890_123_456_789][i / 12 % 6])),
                ("Huge", Val::UInt(u64::MAX - i as u64 / 12 % 6)),
                ("Single", Val::F32([0.1, 16_777_216.0, 3.402_823_5e38, 1.5, -2.25, 1e-10][i / 12 % 6])),
                ("Code", ["2.50", "0042", "1e3", "٣", "12,5", " 7"][i / 12 % 6].into()),
            ],
        ),
        3 => (
            "Message {MessageId} taken from {Queue}",
            vec![
                ("MessageId", format!("{:08x}-0000-4000-8000-{:012x}", i * 7919, i).into()),
                ("Queue", "orders/incoming".into()),
                ("StartedAt", at.plus(-90 * SECOND).iso().into()),
                ("DurationText", format!("00:00:{:02}.5", i % 60).into()),
                ("DurationTicks", (n * 10_000).into()),
                ("Payload", format!("{{\"order\":{{\"id\":{i},\"amount\":1.50,\"ok\":true}},\"kind\":\"k{}\"}}", i % 3).into()),
            ],
        ),
        4 => (
            "Reply of the bank for {TerminalId}",
            vec![
                ("TerminalId", format!("T{:04}", i % 9).into()),
                (
                    "Body",
                    format!(
                        "<Reply Version=\"2.0\"><ErrorCode>{:02}</ErrorCode><Sum cur=\"KZT\">{}</Sum></Reply>",
                        i % 4,
                        i * 10
                    )
                    .into(),
                ),
                ("Card", "4111 1111 1111 1111".into()),
                ("Email", format!("user{}@example.com", i % 8).into()),
            ],
        ),
        5 => (
            "Executed {0} for {1}",
            vec![
                ("0", "sp_get_order".into()),
                ("1", map([("ServiceId", (n % 11).into()), ("Name", "касса".into())])),
                ("Parameters", format!("@p0='{i}', @p1='O''Brien'").into()),
            ],
        ),
        7 => (
            "Cache miss for {Key}",
            vec![
                ("Key", format!("cart:{}", i % 20).into()),
                ("Flag", (i % 24 == 7).into()),
                ("Empty", "".into()),
                ("Nothing", Val::Nil),
                ("Bin", Val::Bin(vec![0, 1, 2, 255])),
                ("Stamp", Val::Time(1_700_000_000 + i as u32)),
                ("IntKeys", Val::Map(vec![(Val::Int(1), "one".into()), ("two".into(), Val::Int(2))])),
            ],
        ),
        8 => (
            "Плановая проверка склада завершена",
            vec![("Склад", "Алматы-1".into()), ("Ячеек", (n * 3).into()), ("🙂", "emoji".into())],
        ),
        9 => {
            let deep = (0..8).fold(Val::Int(n), |inner, level| map([(["a", "b", "c", "d"][level % 4], inner)]));
            (
                "Deep value of {Name}",
                vec![("Name", "line\nbreak \"quote\" \\ tab\t <b>&amp;</b> \u{1}\u{2028}".into()), ("Deep", deep)],
            )
        }
        10 => (
            "Payment {PaymentId} moved to {State}",
            vec![
                ("PaymentId", n.into()),
                ("State", (*rng.pick(&["new", "paid", "refused"])).into()),
                ("UserName", (*rng.pick(&["Alice", "ÅSA", "ИВАН", "straße"])).into()),
            ],
        ),
        _ => ("Heartbeat", vec![]),
    }
}

// ── OTLP: resources, attributes ─────────────────────────────────────────────────────────────────────────────────────────────

fn attribute(key: &str, value: Value) -> Value {
    json!({ "key": key, "value": value })
}
fn text(key: &str, value: impl Into<String>) -> Value {
    attribute(key, json!({ "stringValue": value.into() }))
}
fn whole(key: &str, value: i64) -> Value {
    attribute(key, json!({ "intValue": value.to_string() }))
}
fn real(key: &str, value: f64) -> Value {
    attribute(key, json!({ "doubleValue": number(value) }))
}

/// A double as OTLP/JSON writes it: what JSON has no number for is a text.
fn number(value: f64) -> Value {
    if value.is_nan() {
        json!("NaN")
    } else if value.is_infinite() {
        json!(if value > 0.0 { "Infinity" } else { "-Infinity" })
    } else {
        json!(value)
    }
}

fn resource(service: usize) -> Value {
    json!({ "attributes": [
        text("service.name", SERVICES[service]),
        text("service.version", "2.14.3"),
        text("deployment.environment", "bench"),
        text("host.name", format!("node-{}", service % 2)),
        text("telemetry.sdk.language", "dotnet"),
    ] })
}

// ── OTLP: logs ──────────────────────────────────────────────────────────────────────────────────────────────────────────────

fn log_record(i: usize, at: Instant, span: Option<(&Trace, &Span)>, rng: &mut Rng) -> Value {
    let severity = [9, 9, 9, 13, 17, 5, 1, 21, 10, 0][i % 10];
    let mut attributes = vec![text("thread.name", format!("worker-{}", i % 3)), whole("UserId", (i % 50) as i64)];
    let body = match i % 7 {
        0 => json!({ "stringValue": "Basket closed" }),
        1 => {
            let elapsed = (rng.unit() * 1000.0).round();
            attributes.push(text("{OriginalFormat}", "Call of {Target} took {Elapsed} ms"));
            attributes.push(text("Target", "stock"));
            attributes.push(real("Elapsed", elapsed));
            json!({ "stringValue": format!("Call of stock took {elapsed} ms") })
        }
        2 => json!({ "kvlistValue": { "values": [ text("event", "checkout"), whole("lines", 3) ] } }),
        3 => json!({ "arrayValue": { "values": [ { "stringValue": "a" }, { "intValue": "2" }, { "boolValue": true } ] } }),
        4 => json!({ "doubleValue": 12.5 }),
        5 => json!({ "stringValue": "Товар «чай» закончился" }),
        _ => json!({ "stringValue": "" }),
    };
    if severity >= 17 {
        attributes.push(text("exception.type", "System.TimeoutException"));
        attributes.push(text("exception.message", format!("the call {i} ran out of time")));
        attributes.push(text("exception.stacktrace", "   at Shop.Stock.Client.Ask()\n   at Shop.Cart.Close()"));
    }
    match i % 11 {
        3 => attributes.push(real("odd", [f64::NAN, -0.0, f64::INFINITY, 1e20][i / 11 % 4])),
        5 => {
            attributes.push(attribute("list", json!({ "arrayValue": { "values": [ { "intValue": "9007199254740993" }, {} ] } })))
        }
        7 => attributes.push(attribute("bytes", json!({ "bytesValue": "AAH/" }))),
        9 => attributes.push(attribute("nothing", json!({}))),
        _ => {}
    }
    let severity_text = ["TRACE", "DEBUG", "INFO", "WARN", "ERROR", "FATAL"][if severity == 0 { 2 } else { (severity - 1) / 4 }];
    let mut record = json!({
        "timeUnixNano": at.0.to_string(),
        "observedTimeUnixNano": at.plus(SECOND).0.to_string(),
        "severityNumber": severity,
        "severityText": severity_text,
        "body": body,
        "attributes": attributes,
    });
    if let Some((trace, span)) = span {
        record["traceId"] = json!(trace.id);
        record["spanId"] = json!(span.id);
        record["flags"] = json!(1);
    }
    record
}

// ── OTLP: traces ────────────────────────────────────────────────────────────────────────────────────────────────────────────

pub struct Trace {
    pub id: String,
    pub start: Instant,
    pub spans: Vec<Span>,
}

pub struct Span {
    pub id: String,
    parent: Option<String>,
    service: usize,
    name: &'static str,
    kind: i64,
    start: Instant,
    end: Instant,
    /// 0 unset, 1 ok, 2 error.
    status: i64,
    attributes: Vec<Value>,
    events: Vec<Value>,
    links: Vec<Value>,
}

impl Span {
    fn json(&self, trace: &str) -> Value {
        let mut span = json!({
            "traceId": trace,
            "spanId": self.id,
            "name": self.name,
            "kind": self.kind,
            "startTimeUnixNano": self.start.0.to_string(),
            "endTimeUnixNano": self.end.0.to_string(),
            "attributes": self.attributes,
        });
        if let Some(parent) = &self.parent {
            span["parentSpanId"] = json!(parent);
        }
        if !self.events.is_empty() {
            span["events"] = json!(self.events);
        }
        if !self.links.is_empty() {
            span["links"] = json!(self.links);
        }
        if self.status != 0 {
            span["status"] = json!({ "code": self.status });
            if self.status == 2 {
                span["status"]["message"] = json!("the order could not be saved: «занято»");
            }
        }
        span
    }
}

/// Name, kind, service and attributes of the steps a trace is made of.
type Step = (&'static str, i64, usize, fn(usize) -> Vec<Value>);

const STEPS: [Step; 7] = [
    ("GET /orders/{id}", 2, 0, |i| {
        vec![
            text("http.request.method", "GET"),
            text("http.route", "/orders/{id}"),
            whole("http.response.status_code", if i % 9 == 4 { 500 } else { 200 }),
            text("url.path", format!("/orders/{}", i % 30)),
        ]
    }),
    ("render basket", 1, 1, |i| {
        vec![whole("lines", (i % 5) as i64), attribute("cached", json!({ "boolValue": i.is_multiple_of(2) }))]
    }),
    ("SELECT orders", 3, 0, |i| {
        vec![
            text("db.system", "postgresql"),
            text("db.statement", format!("select * from orders where id = {i}")),
            text("server.address", "db-1"),
        ]
    }),
    ("orders publish", 4, 0, |_| vec![text("messaging.system", "rabbitmq"), text("messaging.destination.name", "orders")]),
    ("orders process", 5, 2, |i| vec![text("messaging.system", "rabbitmq"), real("weight", i as f64 * 0.5)]),
    ("charge", 2, 3, |i| {
        vec![whole("amount", 9_007_199_254_740_993 + i as i64), text("enduser.id", format!("user{}@example.com", i % 8))]
    }),
    ("расчёт доставки", 1, 5, |_| {
        vec![
            text("город", "Алматы"),
            attribute("zones", json!({ "arrayValue": { "values": [ { "stringValue": "A" }, { "stringValue": "B" } ] } })),
            real("odd", f64::NAN),
        ]
    }),
];

fn trace(i: usize, start: Instant, rng: &mut Rng) -> Trace {
    let id = hex(&rng.bytes(16));
    // One trace is long: a page of spans does not hold it.
    let count = if i % 60 == 30 { 240 } else { 1 + i % 9 };
    let trace_lasts = match i % 10 {
        0 => 80_000,
        9 => 4 * SECOND + rng.below(SECOND as u64) as i64,
        _ => MINUTE / 1000 + rng.below(700_000_000) as i64,
    };
    let mut spans: Vec<Span> = Vec::with_capacity(count);
    for n in 0..count {
        let step = &STEPS[if n == 0 { i % 2 } else { (i + n) % STEPS.len() }];
        // The root of one in forty never comes; one in forty-five has two roots.
        let parent = match n {
            0 if i % 40 == 7 => Some("00000000000000aa".to_string()),
            0 => None,
            1 if i % 45 == 8 => None,
            _ => Some(spans[(n - 1) / 2].id.clone()),
        };
        let (begins, lasts) = if n == 0 {
            (0, trace_lasts)
        } else {
            let begins = trace_lasts / (count as i64 + 1) * n as i64 / 2;
            (begins, (trace_lasts - begins) / 2 + n as i64 * 1_000)
        };
        let span_start = start.plus(begins);
        let status = if i % 9 == 4 && n == count - 1 { 2 } else { i64::from(n % 3 == 1) };
        let mut events = Vec::new();
        if status == 2 {
            events.push(json!({
                "timeUnixNano": span_start.plus(lasts / 2).0.to_string(),
                "name": "exception",
                "attributes": [
                    text("exception.type", "Shop.Orders.LockedException"),
                    text("exception.message", format!("order {i} is locked")),
                    text("exception.stacktrace", "   at Shop.Orders.Save()\n   at Shop.Orders.Close()"),
                ],
            }));
        }
        if i % 13 == 5 {
            events.push(json!({
                "timeUnixNano": span_start.plus(10).0.to_string(),
                "name": "message",
                "attributes": [ text("id", format!("m-{n}")), whole("size", 1200) ],
            }));
        }
        let links = if i % 17 == 3 && n == 0 {
            vec![
                json!({ "traceId": hex(&Rng::new(i as u64).bytes(16)), "spanId": "00000000000000bb", "attributes": [ text("why", "retry") ] }),
            ]
        } else {
            Vec::new()
        };
        spans.push(Span {
            id: hex(&rng.bytes(8)),
            parent,
            service: step.2,
            name: step.0,
            kind: step.1,
            start: span_start,
            end: span_start.plus(lasts),
            status,
            attributes: (step.3)(i),
            events,
            links,
        });
    }
    Trace { id, start, spans }
}

// ── OTLP: metrics ───────────────────────────────────────────────────────────────────────────────────────────────────────────

const BOUNDS: [f64; 8] = [0.005, 0.01, 0.05, 0.1, 0.5, 1.0, 2.5, 10.0];
const ODD: [f64; 8] = [f64::NAN, -0.0, 1e20, 9_007_199_254_740_993.0, 5e-324, -1.5, 0.1, f64::INFINITY];

/// The counters an exporter keeps between two exports.
struct MetricState {
    requests: Vec<i64>,
    buckets: Vec<[i64; 9]>,
    sums: Vec<f64>,
}

impl MetricState {
    fn new() -> Self {
        Self { requests: vec![0; 24], buckets: vec![[0; 9]; 8], sums: vec![0.0; 8] }
    }

    /// One export of two services: a counter, gauges, an up-down counter, a delta counter, histograms, and the two kinds the
    /// server passes over.
    fn export(&mut self, tick: usize, origin: Instant, at: Instant, trace: &Trace, rng: &mut Rng) -> (Vec<Value>, usize) {
        let (time, start) = (at.0.to_string(), origin.0.to_string());
        let mut resources = Vec::new();
        let mut rows = 0;
        for service in 0..2usize {
            // The process starts again once: its counters begin from zero.
            if tick == 90 && service == 0 {
                self.requests[..12].fill(0);
                self.buckets[..4].fill([0; 9]);
                self.sums[..4].fill(0.0);
            }
            let mut counters = Vec::new();
            for (r, route) in ["/orders/{id}", "/cart", "/товары"].iter().enumerate() {
                for (c, code) in [200, 404, 500, 503].iter().enumerate() {
                    let n = service * 12 + r * 4 + c;
                    self.requests[n] += rng.below([40, 5, 2, 1][c] + 1) as i64;
                    counters.push(json!({
                        "startTimeUnixNano": start, "timeUnixNano": time, "asInt": self.requests[n].to_string(),
                        "attributes": [ text("http.route", *route), whole("http.response.status_code", *code) ],
                    }));
                }
            }
            let mut durations = Vec::new();
            for (r, route) in ["/orders/{id}", "/cart", "/товары", "/health"].iter().enumerate() {
                let n = service * 4 + r;
                let calls = rng.below(12);
                let mut last = 0.0;
                for _ in 0..calls {
                    last = (rng.unit() * 6.0).powi(3) / 20.0;
                    let bucket = BOUNDS.iter().position(|b| last <= *b).unwrap_or(BOUNDS.len());
                    self.buckets[n][bucket] += 1;
                    self.sums[n] += last;
                }
                let mut point = json!({
                    "startTimeUnixNano": start, "timeUnixNano": time,
                    "count": self.buckets[n].iter().sum::<i64>().to_string(), "sum": self.sums[n],
                    "bucketCounts": self.buckets[n].iter().map(i64::to_string).collect::<Vec<_>>(),
                    "explicitBounds": BOUNDS,
                    "attributes": [ text("http.route", *route) ],
                });
                if calls > 0 && r == 0 {
                    point["exemplars"] = json!([ {
                        "timeUnixNano": time, "asDouble": last, "traceId": trace.id, "spanId": trace.spans[0].id,
                        "filteredAttributes": [ text("user", format!("u{}", tick % 5)) ],
                    } ]);
                }
                durations.push(point);
            }
            let gauge = |value: f64, attributes: Vec<Value>| json!({ "timeUnixNano": time, "asDouble": number(value), "attributes": attributes });
            let cpu: Vec<Value> = (0..3).map(|core| gauge((rng.unit() * 1e4).round() / 1e4, vec![whole("cpu", core)])).collect();
            let mut metrics = vec![
                json!({ "name": "http.server.requests", "unit": "{request}", "description": "Requests answered",
                        "sum": { "dataPoints": counters, "aggregationTemporality": 2, "isMonotonic": true } }),
                json!({ "name": "http.server.duration", "unit": "s",
                        "histogram": { "dataPoints": durations, "aggregationTemporality": 2 } }),
                json!({ "name": "process.cpu.usage", "unit": "1", "gauge": { "dataPoints": cpu } }),
                json!({ "name": "queue.depth", "unit": "{message}", "sum": {
                    "dataPoints": [ { "startTimeUnixNano": start, "timeUnixNano": time, "asInt": (rng.below(90) as i64 - 20).to_string() } ],
                    "aggregationTemporality": 2, "isMonotonic": false } }),
                json!({ "name": "cache.hits", "sum": {
                    "dataPoints": [ { "startTimeUnixNano": at.plus(-MINUTE).0.to_string(), "timeUnixNano": time, "asInt": rng.below(300).to_string(),
                                      "attributes": [ text("cache", "basket") ] } ],
                    "aggregationTemporality": 1, "isMonotonic": true } }),
                json!({ "name": "odd.values", "gauge": { "dataPoints": [ gauge(ODD[tick % ODD.len()], vec![text("место", "склад")]) ] } }),
            ];
            rows += 12 + 4 + 3 + 3;
            if tick.is_multiple_of(10) {
                metrics.push(json!({ "name": "job.duration", "unit": "ms", "histogram": { "aggregationTemporality": 1, "dataPoints": [
                    { "startTimeUnixNano": at.plus(-MINUTE).0.to_string(), "timeUnixNano": time, "count": "3", "sum": 41.5 } ] } }));
                metrics.push(json!({ "name": "gc.pause", "exponentialHistogram": { "aggregationTemporality": 2, "dataPoints": [
                    { "startTimeUnixNano": start, "timeUnixNano": time, "count": "4", "sum": 9.5, "scale": 2, "zeroCount": "1",
                      "positive": { "offset": -2, "bucketCounts": ["1", "2"] } } ] } }));
                metrics.push(json!({ "name": "rpc.latency", "summary": { "dataPoints": [
                    { "startTimeUnixNano": start, "timeUnixNano": time, "count": "10", "sum": 55.0,
                      "quantileValues": [ { "quantile": 0.5, "value": 4.0 }, { "quantile": 0.99, "value": 11.0 } ] } ] } }));
                rows += 3;
            }
            resources.push(json!({ "resource": resource(service), "scopeMetrics": [ { "scope": { "name": "Shop.Meters" }, "metrics": metrics } ] }));
        }
        (resources, rows)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_same_scene_twice_is_the_same_bytes() {
        let bytes = |start| {
            let scene = Scene { start, scale: 1 };
            [Part::Files, Part::Logs].map(|p| scene.batches(p).iter().flat_map(Batch::http_body).collect::<Vec<u8>>())
        };
        assert_eq!(bytes(KEPT_START), bytes(KEPT_START));
        assert_ne!(bytes(KEPT_START), bytes(KEPT_START.plus(HOUR)));
    }

    #[test]
    fn both_parts_have_every_signal_every_way() {
        let scene = Scene { start: KEPT_START, scale: 1 };
        for part in [Part::Files, Part::Logs] {
            let batches = scene.batches(part);
            for path in ["/api/events", "/v1/logs", "/v1/traces", "/v1/metrics"] {
                assert!(batches.iter().any(|b| b.path == path), "{part:?} has no {path}");
            }
            assert!(batches.iter().any(|b| b.gzip) && batches.iter().any(|b| b.grpc.is_some()));
            assert!(batches.iter().any(|b| b.content_type == "application/json"));
        }
    }

    #[test]
    fn the_first_day_is_the_one_it_says() {
        assert_eq!(KEPT_START.iso(), "2026-11-02T00:00:00.0000000Z");
    }
}
