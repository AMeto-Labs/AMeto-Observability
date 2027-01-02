//! Memory and speed of two servers under the same load.
//!
//! Separate processes on different processors disagree with their own copy by more than most changes are worth: so the servers
//! share the SAME processors, each request goes to each of them by turns, and the order turns round. And because a number without
//! its noise says nothing, a second copy of the first server, the control, runs beside them through all of it: what it differs by
//! from the first is what the run cannot tell from nothing.

mod data;

use std::fmt::Write as _;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant as Clock};

use anyhow::{Context, Result, bail};
use serde_json::{Value, json};

use crate::http::{Call, Client, encode};
use crate::run::{PORTS, Runner, fresh_directory};
use crate::step::Vars;
use crate::time::{HOUR, Instant, MINUTE, SECOND};
use data::{Data, GAUGES, HISTOGRAMS, SUMS};

/// The load puts minutes of traffic into every second, so the memory tiers are written out more often than they are by default:
/// a run of ten minutes then sees flushes and merges of every store, as a day of a real server does.
const SETTINGS: [(&str, &str); 7] = [
    ("Ameto__HotTier__MaxAge", "00:00:40"),
    ("Ameto__Traces__HotTierFlushAge", "00:00:40"),
    ("Ameto__Metrics__FlushCheckInterval", "00:00:20"),
    ("Ameto__Replication__Enabled", "false"),
    ("Ameto__RamTargetPercent", "85"),
    ("DOTNET_GCConserveMemory", "5"),
    // .NET counts the processors once, at its start; the same number the affinity gives it.
    ("DOTNET_PROCESSOR_COUNT", ""),
];

/// What one step of the load adds to the time of its telemetry.
const STEP: i64 = 5 * SECOND;
/// The first part of the load, which is not counted: caches are empty and code is not yet compiled.
const WARM_UP: f64 = 0.2;
const EVERY: Duration = Duration::from_secs(1);

pub struct Load {
    pub a: PathBuf,
    /// Without it only the noise is measured: A against its copy.
    pub b: Option<PathBuf>,
    pub work: PathBuf,
    pub port: u16,
    pub time: Duration,
    /// How long the servers are left alone after it, before their memory is read once more.
    pub rest: Duration,
    /// Logical processors of the servers, and of the bench itself.
    pub servers_on: Vec<usize>,
    pub bench_on: Vec<usize>,
}

/// One server of the run and what was measured of it.
struct Side {
    name: &'static str,
    runner: Runner,
    client: Client,
    token: String,
    /// Private bytes, one number a second.
    private: Vec<u64>,
    at_start: u64,
    at_rest: u64,
    processor: Duration,
}

/// The times of one kind of request, one list for each side; the same place in each is the same request.
struct Kind {
    name: &'static str,
    millis: Vec<Vec<f64>>,
    bytes: Vec<u64>,
}

const KEY: &str = "bench-load-key-0123456789abcdef";

impl Load {
    pub async fn run(&self) -> Result<String> {
        crate::process::hold_to(&self.bench_on)?;
        let mut named: Vec<(&'static str, &Path)> = vec![("A", &self.a)];
        named.extend(self.b.as_deref().map(|b| ("B", b)));
        named.push(("control", &self.a));
        let mut sides = Vec::new();
        for (i, (name, server)) in named.into_iter().enumerate() {
            let data = fresh_directory(&self.work.join(format!("load-{name}")))?;
            sides.push(self.start(name, server, &data, self.port + i as u16 * PORTS).await?);
        }
        // What a server takes for itself before it is given anything.
        tokio::time::sleep(Duration::from_secs(10)).await;
        for side in &mut sides {
            side.at_start = side.runner.server().private_bytes()?;
        }

        let mut kinds: Vec<Kind> = Vec::new();
        let (mut failed, mut turn, mut steps) = (Vec::new(), 0usize, 0u64);
        let mut data = Data::new();
        let mut now = Instant::now().plus(-24 * HOUR);
        let begun = Clock::now();
        let (mut next_sample, mut warm) = (Duration::ZERO, false);
        while begun.elapsed() < self.time {
            let counted = begun.elapsed().as_secs_f64() >= self.time.as_secs_f64() * WARM_UP;
            if counted && !warm {
                warm = true;
                for side in &mut sides {
                    side.processor = side.runner.server().processor_time()?;
                }
            }
            now = now.plus(STEP);
            for (kind, call) in calls(&mut data, now, steps) {
                let place = kinds.iter().position(|k| k.name == kind).unwrap_or_else(|| {
                    kinds.push(Kind { name: kind, millis: vec![Vec::new(); sides.len()], bytes: vec![0; sides.len()] });
                    kinds.len() - 1
                });
                turn += 1;
                for j in 0..sides.len() {
                    // Each side comes after each other one as often, and is the first as often.
                    let i = if turn % 2 == 0 { j + turn / 2 } else { sides.len() - 1 - j + turn / 2 } % sides.len();
                    let side = &mut sides[i];
                    let call = if call.header_is_set("X-Seq-ApiKey") { call.clone() } else { call.clone().bearer(&side.token) };
                    let clock = Clock::now();
                    let answer = side.client.send(&call).await?;
                    let millis = clock.elapsed().as_secs_f64() * 1000.0;
                    if !answer.is_success() {
                        failed.push(format!("{kind} to {}: {} {}", side.name, answer.status, crate::http::short(&answer.text())));
                    }
                    if counted {
                        kinds[place].millis[i].push(millis);
                        kinds[place].bytes[i] += answer.body.len() as u64;
                    }
                }
            }
            steps += 1;
            if begun.elapsed() >= next_sample {
                next_sample = begun.elapsed() + EVERY;
                for side in &mut sides {
                    let private = side.runner.server().private_bytes()?;
                    if counted {
                        side.private.push(private);
                    }
                }
            }
        }
        for side in &mut sides {
            side.processor = side.runner.server().processor_time()?.saturating_sub(side.processor);
        }
        tokio::time::sleep(self.rest).await;
        for side in &mut sides {
            side.at_rest = side.runner.server().private_bytes()?;
        }
        if !failed.is_empty() {
            bail!("{} requests failed, the first: {}", failed.len(), failed[0]);
        }
        let report = self.report(&sides, &kinds, steps);
        for side in sides {
            side.runner.kill()?;
        }
        Ok(report)
    }

    async fn start(&self, name: &'static str, server: &Path, data: &Path, port: u16) -> Result<Side> {
        let count = self.servers_on.len().to_string();
        let own = SETTINGS.map(|(n, v)| (n, if v.is_empty() { count.as_str() } else { v }));
        let runner = Runner::start(server, data, port, Vars::default(), &own, &self.servers_on).await?;
        let token = runner.vars.get("token:admin").context("no administrator")?.to_string();
        let mut client = Client::new(port);
        let key = json!({ "name": "load", "key": KEY, "scopes": ["ingest"] });
        let answer = client.send(&Call::json("POST", "/api/auth/keys", &key).bearer(&token)).await?;
        if !answer.is_success() {
            bail!("no key for the load: {} {}", answer.status, answer.text());
        }
        Ok(Side { name, runner, client, token, private: Vec::new(), at_start: 0, at_rest: 0, processor: Duration::ZERO })
    }

    fn report(&self, sides: &[Side], kinds: &[Kind], steps: u64) -> String {
        let mut out = String::new();
        let seconds = self.time.as_secs();
        writeln!(
            out,
            "{seconds} s of load, {steps} steps, the first fifth not counted; all servers on processors {:?}",
            self.servers_on
        )
        .ok();
        write!(out, "\n{:<26}{:>6}", "median / p95, ms", "count").ok();
        for side in sides {
            write!(out, "{:>19}", side.name).ok();
        }
        for side in &sides[1..] {
            write!(out, "{:>13}", format!("{} to A", side.name)).ok();
        }
        writeln!(out).ok();
        // The logarithms of the ratios of each kind: their mean is the same whichever side is above the line.
        let mut logs = vec![Vec::new(); sides.len()];
        for kind in kinds {
            write!(out, "{:<26}{:>6}", kind.name, kind.millis[0].len()).ok();
            for millis in &kind.millis {
                write!(out, "{:>19}", format!("{:.2} / {:.2}", quantile(millis, 0.5), quantile(millis, 0.95))).ok();
            }
            for (i, of) in kind.millis.iter().enumerate().skip(1) {
                let ratio = paired(&kind.millis[0], of);
                logs[i].push(ratio.ln());
                write!(out, "{:>13}", percent(ratio)).ok();
            }
            writeln!(out).ok();
        }
        let mut time = vec![1.0; sides.len()];
        write!(out, "{:<32}{}", "all kinds alike", " ".repeat(19 * sides.len())).ok();
        for i in 1..sides.len() {
            time[i] = (logs[i].iter().sum::<f64>() / logs[i].len().max(1) as f64).exp();
            write!(out, "{:>13}", percent(time[i])).ok();
        }
        writeln!(out).ok();

        let mut row = |name: &str, of: &dyn Fn(&Side) -> f64| {
            write!(out, "{name:<32}").ok();
            for side in sides {
                write!(out, "{:>19}", format!("{:.1}", of(side))).ok();
            }
            let ratios: Vec<f64> = sides.iter().map(|s| of(s) / of(&sides[0]).max(f64::MIN_POSITIVE)).collect();
            for ratio in &ratios[1..] {
                write!(out, "{:>13}", percent(*ratio)).ok();
            }
            writeln!(out).ok();
            ratios
        };
        let mb = |bytes: u64| bytes as f64 / f64::from(1 << 20);
        let processor = row("processor time, s", &|s| s.processor.as_secs_f64());
        row("private MB before the load", &|s| mb(s.at_start));
        let memory = row("private MB under it, median", &|s| mb(middle(&s.private)));
        row("private MB under it, most", &|s| mb(s.private.iter().copied().max().unwrap_or(0)));
        row("private MB at rest after it", &|s| mb(s.at_rest));
        row("MB of answers", &|s| {
            mb(kinds.iter().map(|k| k.bytes[sides.iter().position(|o| o.name == s.name).unwrap_or(0)]).sum())
        });

        let last = sides.len() - 1;
        writeln!(
            out,
            "\nThe noise, A against a copy of itself: times {}, processor {}, memory {}. A difference below it is none.",
            percent(time[last]),
            percent(processor[last]),
            percent(memory[last])
        )
        .ok();
        out
    }
}

/// The requests of one step: what comes in, and every few steps somebody who looks at it.
fn calls(data: &mut Data, now: Instant, step: u64) -> Vec<(&'static str, Call)> {
    let send = |path: &str, kind: &str, body: Vec<u8>| Call::post(path, kind, body).header("X-Seq-ApiKey", KEY);
    let protobuf = "application/x-protobuf";
    let (service, pod) = ((step % 12) as usize, (step / 600) as i64);
    let mut all = vec![
        ("send: logs", send("/v1/logs", protobuf, data.logs(now, 5, 240))),
        ("send: spans", send("/v1/traces", protobuf, data.spans(now, 5, 48))),
        ("send: metrics", send("/v1/metrics", protobuf, data.metrics(now, service, pod, step / 12 + 1))),
    ];
    if step % 2 == 0 {
        all.push(("send: native events", send("/api/events", "application/x-msgpack", data.native(now, 10, 192))));
    }
    let window = |minutes: i64| format!("from={}&to={}", encode(&now.plus(-minutes * MINUTE).iso()), encode(&now.iso()));
    let hour = window(60);
    if step % 4 == 0 {
        let turn = (step / 4) as usize;
        if turn % 2 == 0 {
            all.push(("events", Call::get(format!("/api/events?count=200&{hour}"))));
        } else {
            all.push(("events of a filter", Call::get(format!("/api/events?count=200&{hour}&filter={}", encode("UserId = 42")))));
        }
        let (kind, metric, aggregation, by, quantile) = match turn % 4 {
            0 => ("metric: quantile", HISTOGRAMS[turn / 4 % 8], "quantile", "http.route", json!(0.95)),
            1 => ("metric: rate", SUMS[turn / 4 % 16], "rate", "state", Value::Null),
            2 => ("metric: average", GAUGES[turn / 4 % 12], "avg", "host.name", Value::Null),
            _ => ("metric: rate of a histogram", HISTOGRAMS[(turn / 4 + 3) % 8], "rate", "service.name", Value::Null),
        };
        let body = json!({
            "metric": metric, "from": now.plus(-60 * MINUTE).iso(), "to": now.iso(), "step": "30s",
            "aggregation": aggregation, "quantile": quantile, "groupBy": [by],
        });
        all.push((kind, Call::json("POST", "/api/metrics/query", &body)));
    }
    if step % 16 == 2 {
        let half = window(30);
        let question = encode("select count(*), avg(Elapsed) from stream group by Path");
        all.extend([
            ("events: counts", Call::get(format!("/api/events/counts?{hour}"))),
            ("events: groups", Call::get(format!("/api/events/groups?{hour}"))),
            ("query: select", Call::get(format!("/api/query?q={question}&{hour}"))),
            ("traces", Call::get(format!("/api/traces?limit=100&{half}"))),
            ("trace", Call::get(format!("/api/traces/{}", data.trace))),
            ("traces: service graph", Call::get(format!("/api/traces/service-graph?{half}"))),
        ]);
    }
    all
}

fn sorted(of: &[f64]) -> Vec<f64> {
    let mut all = of.to_vec();
    all.sort_by(f64::total_cmp);
    all
}

fn quantile(of: &[f64], q: f64) -> f64 {
    let all = sorted(of);
    all.get(((all.len().max(1) - 1) as f64 * q) as usize).copied().unwrap_or(0.0)
}

fn middle(of: &[u64]) -> u64 {
    let mut all = of.to_vec();
    all.sort_unstable();
    all.get(all.len() / 2).copied().unwrap_or(0)
}

/// How many times longer `b` takes than `a`: the median over the pairs of the same request, so what slowed both down is out of it.
fn paired(a: &[f64], b: &[f64]) -> f64 {
    let ratios: Vec<f64> = a.iter().zip(b).map(|(a, b)| b / a).collect();
    if ratios.is_empty() { 1.0 } else { quantile(&ratios, 0.5) }
}

fn percent(ratio: f64) -> String {
    format!("{:+.1} %", (ratio - 1.0) * 100.0)
}

/// `4-7` or `0,2,4` as numbers.
pub fn processors(text: &str) -> Result<Vec<usize>, String> {
    let number = |t: &str| t.trim().parse::<usize>().map_err(|_| format!("`{t}` is no number of a processor"));
    let mut all = Vec::new();
    for part in text.split(',') {
        match part.split_once('-') {
            Some((from, to)) => all.extend(number(from)?..=number(to)?),
            None => all.push(number(part)?),
        }
    }
    if all.is_empty() { Err(format!("`{text}` names no processor")) } else { Ok(all) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn processors_are_named_by_ranges_and_by_ones() {
        assert_eq!(processors("4-7"), Ok(vec![4, 5, 6, 7]));
        assert_eq!(processors("0,2, 8-9"), Ok(vec![0, 2, 8, 9]));
        assert!(processors("a-b").is_err());
        assert!(processors("7-4").is_err());
    }

    #[test]
    fn a_pair_that_was_slowed_down_together_changes_nothing() {
        let a = [1.0, 1.0, 50.0, 1.0, 2.0];
        let b = a.map(|ms| ms * 1.5);
        assert!((paired(&a, &b) - 1.5).abs() < 1e-9);
        assert_eq!(percent(1.5), "+50.0 %");
        assert_eq!(percent(0.983), "-1.7 %");
    }

    #[test]
    fn every_kind_of_request_has_its_turn() {
        let mut data = Data::new();
        let mut kinds: Vec<&str> = (0..64).flat_map(|i| calls(&mut data, Instant::now(), i)).map(|(kind, _)| kind).collect();
        kinds.sort_unstable();
        kinds.dedup();
        assert_eq!(kinds.len(), 16, "{kinds:?}");
    }
}
