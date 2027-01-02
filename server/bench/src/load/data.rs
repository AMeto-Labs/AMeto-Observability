//! The telemetry of the load: twelve services that write logs, traces and metrics as the OpenTelemetry SDK of .NET does, and one
//! that sends the native form. Made up, and the same bytes for the same step on every run but for the times.

use crate::rng::Rng;
use crate::time::{Instant, MINUTE, SECOND};
use crate::wire::{Val, array_header, bytes_field, double_field, fixed64_field, hex, msgpack, varint_field};

pub const SERVICES: [&str; 12] = [
    "shop-api",
    "shop-web",
    "orders-api",
    "orders-worker",
    "billing-api",
    "billing-worker",
    "stock-api",
    "users-api",
    "mail-worker",
    "search-api",
    "gateway",
    "reports-api",
];
const STATES: [&str; 6] = ["new", "paid", "packed", "sent", "closed", "refused"];
const TEMPLATES: [&str; 7] = [
    "Request {Method} {Path} answered {StatusCode} in {Elapsed} ms",
    "Order {OrderId} of user {UserId} is {State}",
    "Executed DbCommand ({Elapsed} ms) [Parameters=[{Parameters}], CommandTimeout='30']",
    "Message {MessageId} taken from queue {Queue} after {Elapsed} ms",
    "Cache miss for {Key}, read from {Source}",
    "Payment {PaymentId} moved to {State} by {Actor}",
    "Retry {Attempt} of {Operation} in {Delay} ms",
];
pub const GAUGES: [&str; 12] = [
    "process.cpu.utilization",
    "process.memory.usage",
    "dotnet.gc.last_collection.heap.size",
    "dotnet.gc.last_collection.fragmentation",
    "dotnet.thread_pool.queue.length",
    "dotnet.thread_pool.thread.count",
    "db.client.connections.usage",
    "kestrel.active_connections",
    "http.server.active_requests",
    "queue.depth",
    "cache.entries",
    "jobs.waiting",
];
pub const SUMS: [&str; 16] = [
    "dotnet.gc.collections",
    "dotnet.gc.heap.total_allocated",
    "dotnet.exceptions",
    "dotnet.jit.compiled_methods",
    "dotnet.monitor.lock_contentions",
    "orders.created",
    "orders.closed",
    "cache.hits",
    "cache.misses",
    "messages.sent",
    "messages.received",
    "payments.accepted",
    "payments.refused",
    "bytes.read",
    "bytes.written",
    "db.client.commands",
];
pub const HISTOGRAMS: [&str; 8] = [
    "http.server.request.duration",
    "http.client.request.duration",
    "db.client.operation.duration",
    "queue.process.duration",
    "kestrel.connection.duration",
    "dns.lookup.duration",
    "cache.read.duration",
    "jobs.run.duration",
];
const BOUNDS: [f64; 14] = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1.0, 2.5, 5.0, 7.5, 10.0];
/// Points in one export of one service: every gauge has 6 series, every counter 8, every histogram 30.
#[cfg(test)]
pub const POINTS: usize = GAUGES.len() * 6 + SUMS.len() * 8 + HISTOGRAMS.len() * 30;

/// A message inside a message: what `build` writes, with its tag and its length in front.
fn message(out: &mut Vec<u8>, field: u32, build: impl FnOnce(&mut Vec<u8>)) {
    let mut inner = Vec::with_capacity(256);
    build(&mut inner);
    bytes_field(out, field, &inner);
}

fn text(out: &mut Vec<u8>, field: u32, value: &str) {
    bytes_field(out, field, value.as_bytes());
}

fn attribute(out: &mut Vec<u8>, field: u32, key: &str, value: &Val) {
    message(out, field, |pair| {
        text(pair, 1, key);
        message(pair, 2, |any| match value {
            Val::Str(s) => text(any, 1, s),
            Val::Int(n) => varint_field(any, 3, *n as u64),
            Val::F64(n) => double_field(any, 4, *n),
            other => unreachable!("{other:?} is no value of the load"),
        });
    });
}

fn nanos(at: Instant) -> u64 {
    at.0 as u64
}

pub struct Data {
    rng: Rng,
    routes: Vec<String>,
    templates: Vec<String>,
    stack: String,
    /// The trace of the newest batch of spans, to be asked for.
    pub trace: String,
}

impl Data {
    pub fn new() -> Self {
        let routes = (0..40)
            .map(|i| {
                let thing = ["orders", "items", "users", "carts", "bills", "stock", "search", "reports"][i % 8];
                let action = ["{id}", "list", "find", "{id}/lines", "export"][i / 8];
                format!("/api/v1/{thing}/{action}")
            })
            .collect();
        let templates = (0..70)
            .map(|i| if i < 7 { TEMPLATES[i].to_string() } else { format!("{} (step {})", TEMPLATES[i % 7], i / 7) })
            .collect();
        let stack = (0..22)
            .map(|i| {
                let line = 20 + i * 7;
                format!("   at Shop.Domain.Handlers.Step{i}.HandleAsync(Command command, CancellationToken ct) in /src/Shop.Domain/Handlers/Step{i}.cs:line {line}")
            })
            .collect::<Vec<_>>()
            .join("\n");
        Self { rng: Rng::new(0x10ad), routes, templates, stack, trace: String::new() }
    }

    fn below(&mut self, n: u64) -> i64 {
        self.rng.below(n) as i64
    }

    fn resource(out: &mut Vec<u8>, service: &str, pod: i64) {
        message(out, 1, |r| {
            attribute(r, 1, "service.name", &service.into());
            attribute(r, 1, "service.version", &"2.14.3".into());
            attribute(r, 1, "service.instance.id", &format!("{service}-{pod}").into());
            attribute(r, 1, "telemetry.sdk.name", &"opentelemetry".into());
            attribute(r, 1, "telemetry.sdk.language", &"dotnet".into());
            attribute(r, 1, "deployment.environment", &"trial".into());
        });
    }

    fn route(&mut self) -> usize {
        self.rng.below(40) as usize
    }

    fn path(&mut self, route: usize) -> String {
        let id = self.rng.below(200_000).to_string();
        self.routes[route].replace("{id}", &id)
    }

    /// `count` log records of the seconds before `at`, spread over the services.
    pub fn logs(&mut self, at: Instant, seconds: i64, count: usize) -> Vec<u8> {
        let mut out = Vec::with_capacity(count * 600);
        let mut of_service = [0usize; 12];
        for _ in 0..count {
            of_service[self.rng.below(12) as usize] += 1;
        }
        let mut done = 0;
        for (service, &records) in SERVICES.iter().zip(&of_service) {
            message(&mut out, 1, |batch| {
                Self::resource(batch, service, 0);
                message(batch, 2, |scope| {
                    message(scope, 1, |s| text(s, 1, "Shop.Domain"));
                    for _ in 0..records {
                        let moment = at.plus(-seconds * SECOND * done as i64 / count as i64);
                        done += 1;
                        message(scope, 2, |record| self.log_record(record, moment));
                    }
                });
            });
        }
        out
    }

    fn log_record(&mut self, out: &mut Vec<u8>, at: Instant) {
        let chance = self.below(100);
        let (severity, level) = match chance {
            0..15 => (5, "Debug"),
            15..85 => (9, "Information"),
            85..95 => (13, "Warning"),
            _ => (17, "Error"),
        };
        // A few templates write most of the records, as in any real log.
        let template = (self.rng.unit().powi(2) * 70.0) as usize;
        fixed64_field(out, 1, nanos(at));
        varint_field(out, 2, severity);
        text(out, 3, level);
        let body = if chance % 20 == 7 {
            format!("Imported file part-{:08x}.csv with {} rows in {} ms", self.below(1 << 30), self.below(9000), self.below(900))
        } else {
            self.templates[template].clone()
        };
        message(out, 5, |b| text(b, 1, &body));
        let route = self.route();
        let attributes: [(&str, Val); 10] = [
            ("RequestId", format!("0HN{:08X}:{:08X}", self.below(1 << 30), self.below(64)).into()),
            ("ConnectionId", format!("0HN{:08X}", self.below(1 << 30)).into()),
            ("SourceContext", format!("Shop.Domain.Handlers.Step{}", template % 22).into()),
            ("Path", self.path(route).into()),
            ("Method", if self.below(4) == 0 { "POST" } else { "GET" }.into()),
            ("StatusCode", if severity == 17 { 500 } else { 200 }.into()),
            ("Elapsed", (self.below(40_000) as f64 / 100.0).into()),
            ("UserId", self.below(5000).into()),
            ("OrderId", self.below(1_000_000).into()),
            ("State", (*self.rng.pick(&STATES)).into()),
        ];
        for (key, value) in &attributes {
            attribute(out, 6, key, value);
        }
        if severity == 17 {
            attribute(out, 6, "exception.type", &"System.InvalidOperationException".into());
            attribute(out, 6, "exception.message", &format!("Order {} is closed", self.below(1_000_000)).into());
            let stack = format!("System.InvalidOperationException: the order is closed\n{}", self.stack);
            attribute(out, 6, "exception.stacktrace", &stack.into());
        }
        if self.below(3) == 0 {
            let id = self.rng.bytes(16);
            bytes_field(out, 9, &id);
            bytes_field(out, 10, &id[..8]);
        }
        fixed64_field(out, 11, nanos(at));
    }

    /// The native form: a MessagePack array of events, every fifth with an exception.
    pub fn native(&mut self, at: Instant, seconds: i64, count: usize) -> Vec<u8> {
        let mut out = Vec::with_capacity(count * 700);
        array_header(&mut out, count);
        for i in 0..count {
            let failed = i % 5 == 0;
            let moment = at.plus(-seconds * SECOND * (count - i) as i64 / count as i64);
            let route = self.route();
            let template = self.rng.below(70) as usize;
            let mut event: Vec<(Val, Val)> = [
                ("@t", Val::from(moment.iso())),
                ("@mt", self.templates[template].clone().into()),
                ("@l", if failed { "Error" } else { "Information" }.into()),
                ("service.name", "legacy-host".into()),
                ("RequestId", format!("0HN{:08X}", self.below(1 << 30)).into()),
                ("Path", self.routes[route].clone().into()),
                ("State", (*self.rng.pick(&STATES)).into()),
                ("UserId", self.below(5000).to_string().into()),
            ]
            .map(|(k, v)| (Val::from(k), v))
            .into();
            if failed {
                let exception = crate::wire::map([
                    ("type", "System.InvalidOperationException".into()),
                    ("msg", format!("Order {} is closed", self.below(1_000_000)).into()),
                    ("stk", self.stack.clone().into()),
                ]);
                event.push(("@x".into(), exception));
            }
            msgpack(&mut out, &Val::Map(event));
        }
        out
    }

    /// `traces` traces through three services, two spans in each: a request and a query of a database.
    pub fn spans(&mut self, at: Instant, seconds: i64, traces: usize) -> Vec<u8> {
        let mut out = Vec::with_capacity(traces * 6 * 500);
        let ids: Vec<Vec<u8>> = (0..traces).map(|_| self.rng.bytes(16)).collect();
        self.trace = hex(&ids[0]);
        for hop in 0..3usize {
            message(&mut out, 1, |batch| {
                Self::resource(batch, SERVICES[(hop * 4 + 2) % 12], 0);
                message(batch, 2, |scope| {
                    message(scope, 1, |s| text(s, 1, "Microsoft.AspNetCore"));
                    for (i, id) in ids.iter().enumerate() {
                        let begun = at.plus(-seconds * SECOND * i as i64 / traces as i64);
                        let (route, millis) = (self.route(), (self.rng.unit() * 6.0).exp());
                        for query in [false, true] {
                            message(scope, 2, |span| self.span(span, id, begun, hop, query, route, millis));
                        }
                    }
                });
            });
        }
        out
    }

    #[allow(clippy::too_many_arguments)]
    fn span(&mut self, out: &mut Vec<u8>, trace: &[u8], begun: Instant, hop: usize, query: bool, route: usize, millis: f64) {
        let root = &trace[..8];
        bytes_field(out, 1, trace);
        if hop == 0 && !query {
            bytes_field(out, 2, root);
        } else {
            let id = self.rng.bytes(8);
            bytes_field(out, 2, &id);
            bytes_field(out, 4, root);
        }
        let method = if route % 4 == 0 { "POST" } else { "GET" };
        let name = if query { "SELECT shop".to_string() } else { format!("{method} {}", self.routes[route]) };
        text(out, 5, &name);
        varint_field(out, 6, if query { 3 } else { 2 });
        let step = hop + usize::from(query);
        let from = begun.plus((hop * 2 + usize::from(query)) as i64 * (SECOND / 1000));
        fixed64_field(out, 7, nanos(from));
        fixed64_field(out, 8, nanos(from.plus((millis / (1 + step) as f64 * 1e6) as i64)));
        let attributes: Vec<(&str, Val)> = if query {
            let statement = format!("SELECT id, state, total FROM orders WHERE id = @p{} AND state = @s", self.below(6));
            vec![
                ("db.system", "postgresql".into()),
                ("db.name", "shop".into()),
                ("db.statement", statement.into()),
                ("server.address", "db-1".into()),
            ]
        } else {
            vec![
                ("http.request.method", method.into()),
                ("http.route", self.routes[route].clone().into()),
                ("url.path", self.path(route).into()),
                ("http.response.status_code", if self.below(50) == 0 { 500 } else { 200 }.into()),
                ("server.address", "shop.test".into()),
                ("user_agent.original", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)".into()),
            ]
        };
        for (key, value) in &attributes {
            attribute(out, 9, key, value);
        }
        if self.below(40) == 0 {
            message(out, 11, |event| {
                fixed64_field(event, 1, nanos(begun));
                text(event, 2, "exception");
                attribute(event, 3, "exception.type", &"System.TimeoutException".into());
                attribute(event, 3, "exception.message", &"no answer in time".into());
            });
            message(out, 15, |status| varint_field(status, 3, 2));
        }
    }

    /// One export of one service: `POINTS` points. Few routes are busy: most histograms are as they were an export ago.
    pub fn metrics(&mut self, at: Instant, service: usize, pod: i64, tick: u64) -> Vec<u8> {
        let mut out = Vec::with_capacity(160_000);
        let host: Val = format!("{}-{pod:04x}", SERVICES[service]).into();
        let (now, since) = (nanos(at), nanos(at.plus(-(tick as i64) * MINUTE)));
        message(&mut out, 1, |batch| {
            Self::resource(batch, SERVICES[service], pod);
            message(batch, 2, |scope| {
                message(scope, 1, |s| text(s, 1, "Shop"));
                for name in GAUGES {
                    metric(scope, name, "1", 5, |gauge| {
                        for state in STATES {
                            message(gauge, 1, |point| {
                                fixed64_field(point, 3, now);
                                double_field(point, 4, self.rng.unit() * 1000.0);
                                attribute(point, 7, "host.name", &host);
                                attribute(point, 7, "state", &state.into());
                            });
                        }
                    });
                }
                for name in SUMS {
                    metric(scope, name, "{count}", 7, |sum| {
                        for i in 0..8 {
                            message(sum, 1, |point| {
                                fixed64_field(point, 2, since);
                                fixed64_field(point, 3, now);
                                fixed64_field(point, 6, tick * (i + 3) + self.rng.below(3));
                                attribute(point, 7, "host.name", &host);
                                attribute(point, 7, "state", &STATES[i as usize % 6].into());
                                attribute(point, 7, "kind", &if i < 6 { "a" } else { "b" }.into());
                            });
                        }
                        varint_field(sum, 2, 2);
                        varint_field(sum, 3, 1);
                    });
                }
                for name in HISTOGRAMS {
                    metric(scope, name, "s", 9, |histogram| {
                        for i in 0..30 {
                            message(histogram, 1, |point| self.histogram(point, i, tick, (since, now), &host));
                        }
                        varint_field(histogram, 2, 2);
                    });
                }
            });
        });
        out
    }

    fn histogram(&mut self, out: &mut Vec<u8>, series: u64, tick: u64, (since, now): (u64, u64), host: &Val) {
        let moved = tick
            / if series % 6 == 0 {
                1
            } else if series % 6 < 3 {
                4
            } else {
                40
            };
        let counts: Vec<u64> = (0..=BOUNDS.len() as u64).map(|bucket| moved * ((bucket * 7 + series) % 5)).collect();
        let count: u64 = counts.iter().sum();
        fixed64_field(out, 2, since);
        fixed64_field(out, 3, now);
        fixed64_field(out, 4, count);
        double_field(out, 5, count as f64 * 0.07);
        bytes_field(out, 6, &counts.iter().flat_map(|n| n.to_le_bytes()).collect::<Vec<_>>());
        bytes_field(out, 7, &BOUNDS.iter().flat_map(|n| n.to_le_bytes()).collect::<Vec<_>>());
        if series == 3 {
            let id = self.rng.bytes(16);
            message(out, 8, |exemplar| {
                fixed64_field(exemplar, 2, now);
                double_field(exemplar, 3, 0.3);
                bytes_field(exemplar, 4, &id[..8]);
                bytes_field(exemplar, 5, &id);
            });
        }
        attribute(out, 9, "host.name", host);
        attribute(out, 9, "http.route", &self.routes[series as usize].clone().into());
        attribute(out, 9, "http.request.method", &if series % 4 == 0 { "POST" } else { "GET" }.into());
        attribute(out, 9, "http.response.status_code", &if series % 9 == 0 { 500 } else { 200 }.into());
    }
}

fn metric(out: &mut Vec<u8>, name: &str, unit: &str, kind: u32, points: impl FnOnce(&mut Vec<u8>)) {
    message(out, 2, |metric| {
        text(metric, 1, name);
        text(metric, 3, unit);
        message(metric, kind, points);
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_load_is_the_same_on_every_run() {
        let at = Instant::day(2027, 1, 2);
        let all =
            |data: &mut Data| [data.logs(at, 5, 40), data.spans(at, 5, 4), data.metrics(at, 3, 1, 50), data.native(at, 5, 20)];
        let (mut a, mut b) = (Data::new(), Data::new());
        assert_eq!(all(&mut a), all(&mut b));
        assert_eq!(a.trace, b.trace);
        assert_ne!(all(&mut a), all(&mut Data::new()), "the next step is another one");
    }

    #[test]
    fn an_export_has_as_many_points_as_it_says() {
        assert_eq!(POINTS, 440);
        let sent = Data::new().metrics(Instant::day(2027, 1, 2), 0, 0, 1);
        let host = b"host.name";
        assert_eq!(sent.windows(host.len()).filter(|w| w == host).count(), POINTS);
    }
}
