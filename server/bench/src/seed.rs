//! Makes a data directory: starts a server over nothing, sends it the scene and the settings, and leaves what it wrote.
//!
//! The scene goes in two parts. After the first the server is stopped as a service is, so it writes its files. After the second
//! it is killed, so the last hour lies in its write-ahead logs alone: both are formats a later version has to read.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};

use crate::answer::Answered;
use crate::http::short;
use crate::inspect;
use crate::run::{Runner, fresh_directory};
use crate::scene::{Part, Scene};
use crate::settings;
use crate::step::{Step, Vars, What};
use crate::time::Instant;

/// What is known of a directory, in `bench.json` beside its `data`.
#[derive(Serialize, Deserialize, Clone, Debug)]
pub struct Directory {
    /// The release that wrote it.
    pub release: String,
    /// The start of the six hours, in nanoseconds since 1970.
    pub start: i64,
    pub scale: usize,
    /// Events, spans and points the release took.
    pub sent: usize,
    /// Ids and keys of what was made in it.
    pub vars: BTreeMap<String, String>,
    /// What the release would not take, and how it said so.
    pub refused: Vec<String>,
    /// The versions of its files: kind, version, how many.
    pub formats: Vec<(String, String, usize)>,
}

impl Directory {
    pub fn read(root: &Path) -> Result<Self> {
        let path = root.join("bench.json");
        let text = std::fs::read_to_string(&path).with_context(|| path.display().to_string())?;
        serde_json::from_str(&text).with_context(|| path.display().to_string())
    }

    pub fn scene(&self) -> Scene {
        Scene { start: Instant(self.start), scale: self.scale }
    }

    pub fn vars(&self) -> Vars {
        Vars(self.vars.clone())
    }
}

pub struct Seed {
    pub server: PathBuf,
    pub release: String,
    /// The directory to make: `data` and `bench.json` come into it.
    pub to: PathBuf,
    pub start: Instant,
    pub scale: usize,
    pub port: u16,
    /// How long the server goes on over its files before the second part, for its background work to happen.
    pub rest: Duration,
    /// Settings of this release alone.
    pub settings: Vec<(String, String)>,
}

impl Seed {
    pub async fn make(&self) -> Result<Directory> {
        let root = fresh_directory(&self.to)?;
        let data = root.join("data");
        let scene = Scene { start: self.start, scale: self.scale };
        let mut refused = Vec::new();

        let mut runner = self.runner(&data, Vars::default()).await?;
        for (name, _, key) in settings::KEYS {
            runner.vars.set(name, key);
        }
        take_all(&mut runner, settings::first_keys(), &mut refused).await?;
        let mut sent = send_all(&mut runner, &scene, Part::Files, &mut refused).await?;
        take_all(&mut runner, settings::users(), &mut refused).await?;
        runner.sign_in().await?;
        take_all(&mut runner, settings::others(), &mut refused).await?;
        let vars = known(&runner.vars);
        runner.stop()?;

        let mut runner = self.runner(&data, vars.clone()).await?;
        runner.settle(Duration::from_secs(120)).await?;
        tokio::time::sleep(self.rest).await;
        sent += send_all(&mut runner, &scene, Part::Logs, &mut refused).await?;
        // The logs are written to the disk every two seconds by default: the kill is to find all of it there.
        tokio::time::sleep(Duration::from_secs(3)).await;
        runner.kill()?;

        let directory = Directory {
            release: self.release.clone(),
            start: self.start.0,
            scale: self.scale,
            sent,
            vars: vars.0,
            refused,
            formats: inspect::versions(&data)?.into_iter().map(|((kind, version), (files, _))| (kind, version, files)).collect(),
        };
        std::fs::write(root.join("bench.json"), serde_json::to_string_pretty(&directory)? + "\n")?;
        Ok(directory)
    }

    async fn runner(&self, data: &Path, vars: Vars) -> Result<Runner> {
        let own: Vec<(&str, &str)> = self.settings.iter().map(|(n, v)| (n.as_str(), v.as_str())).collect();
        Runner::start(&self.server, data, self.port, vars, &own, &[]).await
    }
}

/// The values that stay true after the run: not its tokens, not its ports.
fn known(vars: &Vars) -> Vars {
    Vars(
        vars.0
            .iter()
            .filter(|(n, _)| !n.starts_with("token:") && !n.starts_with("sink"))
            .map(|(n, v)| (n.clone(), v.clone()))
            .collect(),
    )
}

async fn take_all(runner: &mut Runner, steps: Vec<Step>, refused: &mut Vec<String>) -> Result<()> {
    for step in steps {
        let mut step = step;
        let mut answer = runner.ask(&step).await?;
        // A release before a tool was made does not know it: the profile then goes without it.
        while let Some(name) = unknown_tool(&answer) {
            let What::Http(call) = &mut step.what else { break };
            call.body = String::from_utf8_lossy(&call.body).replacen(&format!("\"{name}\""), "\"logs_search\"", 1).into_bytes();
            answer = runner.ask(&step).await?;
        }
        if !(200..300).contains(&answer.status) {
            refused.push(format!(
                "{}: {} answered {} {}",
                answer.name,
                answer.asks,
                answer.status,
                short(&String::from_utf8_lossy(&answer.body))
            ));
        } else if let Some(lost) = step.captures.iter().find(|c| runner.vars.get(c.name).is_none()) {
            refused.push(format!("{}: {} gave no {} at {}", answer.name, answer.asks, lost.name, lost.at));
        }
    }
    Ok(())
}

/// The name in `{"error":"'queries_list' is not a tool.",…}`.
fn unknown_tool(answer: &Answered) -> Option<String> {
    let text = std::str::from_utf8(&answer.body).ok()?;
    let (name, _) = text.split_once("' is not a tool.")?;
    Some(name.rsplit_once('\'')?.1.to_string()).filter(|n| n != "logs_search")
}

async fn send_all(runner: &mut Runner, scene: &Scene, part: Part, refused: &mut Vec<String>) -> Result<usize> {
    let (mut sent, mut failed, mut rows) = (0, 0, 0);
    for batch in &scene.batches(part) {
        let answer = runner.ingest(batch).await?;
        let fine = answer.status == 200
            && answer.header("trailer:grpc-status").or(answer.header("grpc-status")).is_none_or(|s| s == "0");
        sent += 1;
        if fine {
            rows += batch.rows;
        } else {
            failed += 1;
            let line =
                format!("{part:?}: {} {} answered {} {}", batch.path, batch.content_type, answer.status, short(&answer.text()));
            if !refused.contains(&line) {
                refused.push(line);
            }
        }
    }
    if failed * 2 > sent {
        bail!("{failed} of {sent} batches were refused:\n{}", refused.join("\n"));
    }
    Ok(rows)
}

/// Writes the segment a peer sends (`assets/peer-segment.gz`): events of a server that is node 7.
pub async fn peer_segment(server: &Path, work: &Path, to: &Path, port: u16) -> Result<()> {
    let data = fresh_directory(work)?.join("data");
    let mut runner = Runner::start(server, &data, port, Vars::default(), &[("Ameto__NodeId", "7")], &[]).await?;
    runner.vars.set("key:all", settings::KEYS[0].2);
    take_all(&mut runner, settings::first_keys(), &mut Vec::new()).await?;
    let start = Instant(1_790_812_800_000_000_000); // 2026-10-01T00:00:00Z
    for batch in (Scene { start, scale: 1 }).batches(Part::Files).iter().filter(|b| b.path == "/api/events").take(1) {
        runner.ingest(batch).await?;
    }
    runner.stop()?;
    let mut files: Vec<PathBuf> =
        std::fs::read_dir(data.join("segments"))?.map(|e| e.map(|e| e.path())).collect::<Result<_, _>>()?;
    files.sort();
    let largest = files.iter().max_by_key(|f| f.metadata().map_or(0, |m| m.len())).context("the server wrote no segment")?;
    std::fs::write(to, crate::http::gzip(&std::fs::read(largest)?)).with_context(|| to.display().to_string())
}
