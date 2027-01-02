//! A server over a copy of a directory, asked step by step.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use anyhow::{Context, Result, bail};
use serde_json::{Value, json};

use crate::answer::Answered;
use crate::http::{Answer, Call, Client, grpc};
use crate::plant::Planter;
use crate::process::{ADMIN_PASSWORD, Launch, Server};
use crate::scene::Batch;
use crate::sink::Sink;
use crate::step::{Capture, Step, Vars, What, Who};
use crate::time::Instant;

/// The users of every directory, and their passwords. The first administrator is the server's own.
pub const USERS: [(&str, &str); 5] = [
    ("admin", ADMIN_PASSWORD),
    ("manager", "bench-manager-password-1"),
    ("viewer", "bench-viewer-password-1"),
    ("logs-only", "bench-logs-only-password-1"),
    ("blocked", "bench-blocked-password-1"),
];

/// What the oldest releases gave their first administrator: a constant of their public source.
const FIRST_PASSWORD: &str = "123123";

const MCP_PROTOCOL: &str = "2025-06-18";

/// What a client of `/mcp` says first.
pub fn hello() -> Value {
    json!({ "protocolVersion": MCP_PROTOCOL, "capabilities": {}, "clientInfo": { "name": "bench", "version": "1" } })
}

/// Ports of one run: the server's, its gRPC's, the sink's, the sink's for mail.
pub const PORTS: u16 = 4;

pub struct Runner {
    pub server: Option<Server>,
    pub vars: Vars,
    /// What the server made up while it was asked.
    made: Vars,
    /// The session of each AI profile that has asked something.
    sessions: BTreeMap<&'static str, String>,
    since: Instant,
    client: Client,
    sink: Sink,
    port: u16,
    grpc_port: u16,
    /// Spoils every answer on the side, to see that it would be noticed.
    pub planter: Option<Planter>,
}

impl Runner {
    /// Starts `server` over `data`, which it will change, with settings of this run over those of the bench.
    pub async fn start(
        server: &Path,
        data: &Path,
        port: u16,
        vars: Vars,
        own: &[(&str, &str)],
        processors: &[usize],
    ) -> Result<Self> {
        let since = Instant::now();
        let sink = Sink::open(port + 2).await.with_context(|| format!("the sink on port {}", port + 2))?;
        let proxy = format!("http://127.0.0.1:{}", port + 2);
        let mut settings: Vec<(String, String)> = own.iter().map(|(name, value)| ((*name).into(), (*value).into())).collect();
        settings.extend([
            ("HTTP_PROXY".into(), proxy.clone()),
            ("HTTPS_PROXY".into(), proxy),
            ("NO_PROXY".into(), "127.0.0.1,localhost".into()),
        ]);
        let launch = Launch {
            server: server.to_path_buf(),
            data: data.to_path_buf(),
            port,
            grpc_port: port + 1,
            settings,
            processors: processors.to_vec(),
        };
        let server = Server::start(launch).await?;
        // Releases before v1.0.7.49 know no gRPC: the batches meant for it then go over HTTP.
        let grpc_port = if tokio::net::TcpStream::connect(("127.0.0.1", port + 1)).await.is_ok() { port + 1 } else { 0 };
        let mut vars = vars;
        vars.set("sink", (port + 2).to_string());
        vars.set("sink-mail", (port + 3).to_string());
        let mut runner = Self {
            server: Some(server),
            vars,
            made: Vars::default(),
            sessions: BTreeMap::new(),
            since,
            client: Client::new(port),
            sink,
            port,
            grpc_port,
            planter: None,
        };
        runner.sign_in().await?;
        Ok(runner)
    }

    pub fn server(&self) -> &Server {
        self.server.as_ref().expect("the server runs until `stop`")
    }

    /// One sign-in for each user: a server takes ten a minute from one address.
    pub async fn sign_in(&mut self) -> Result<()> {
        for (name, password) in USERS {
            if name == "blocked" {
                continue;
            }
            let mut answer = self.login(name, password).await?;
            if name == "admin" && answer.status == 401 {
                // Releases before v1.0.7.10 know no setting for it: their first administrator has the password of their source.
                let first = self.login(name, FIRST_PASSWORD).await?;
                if first.is_success() {
                    self.change_first_password(first.json()?["token"].as_str().context("no token")?).await?;
                    answer = self.login(name, password).await?;
                }
            }
            if answer.is_success() {
                self.vars.set(format!("token:{name}"), answer.json()?["token"].as_str().context("no token")?);
            } else if name == "admin" || self.vars.get(&format!("id:{name}")).is_some() {
                bail!("{name} cannot sign in ({} {}): is this the directory that was made?", answer.status, answer.text());
            }
        }
        Ok(())
    }

    async fn login(&mut self, name: &str, password: &str) -> Result<Answer> {
        self.client.send(&Call::json("POST", "/api/auth/login", &json!({ "username": name, "password": password }))).await
    }

    async fn change_first_password(&mut self, token: &str) -> Result<()> {
        let users = self.client.send(&Call::get("/api/users").bearer(token)).await?.json()?;
        let admin = users.as_array().into_iter().flatten().find(|u| u["username"] == "admin").context("no administrator")?;
        let path = format!("/api/users/{}/password", admin["id"].as_str().context("no id")?);
        let answer = self.client.send(&Call::json("PATCH", path, &json!({ "password": ADMIN_PASSWORD })).bearer(token)).await?;
        if !answer.is_success() {
            bail!("the first password stays: {} {}", answer.status, answer.text());
        }
        Ok(())
    }

    /// Waits until the stores have read their files and the files of an older format are written anew.
    pub async fn settle(&mut self, limit: Duration) -> Result<Value> {
        let end = tokio::time::Instant::now() + limit;
        let call = self.with_who(Call::get("/api/diagnostics"), crate::step::ADMIN);
        loop {
            let answer = self.client.send(&call).await?;
            let state = answer.json().unwrap_or_default();
            let ready = ["logsAvailability", "metricsAvailability", "tracesAvailability"]
                .iter()
                .all(|name| state[name].is_null() || state[name] == "available");
            let migrated = state["logsMigrationState"].is_null()
                || matches!(state["logsMigrationState"].as_str(), Some("idle" | "off"))
                    && state["logsMigrationWaitingFiles"] == 0;
            if ready && migrated {
                return Ok(state);
            }
            if tokio::time::Instant::now() > end {
                bail!("the server is not ready after {} s: {state}", limit.as_secs());
            }
            tokio::time::sleep(Duration::from_millis(250)).await;
        }
    }

    fn with_who(&self, call: Call, who: Who) -> Call {
        let named = |name: &str| self.vars.get(name).unwrap_or("none").to_string();
        match who {
            Who::Nobody => call,
            Who::User(name) => call.bearer(&named(&format!("token:{name}"))),
            Who::Profile(name) => call.bearer(&named(name)),
            Who::Key(name) => call.header("X-Seq-ApiKey", named(name)),
        }
    }

    /// What a client of `/mcp` adds to every request after its first: the session the server gave it, opened here when there is
    /// none yet. A step that says `Mcp-Session-Id` itself goes as it is, and without the header when that is empty.
    async fn in_session(&mut self, mut call: Call, who: Who) -> Result<Call> {
        const SESSION: &str = "Mcp-Session-Id";
        let Who::Profile(profile) = who else { return Ok(call) };
        if call.path != "/mcp" || holds(&call.body, b"\"initialize\"") {
            return Ok(call);
        }
        if call.headers.iter().any(|(name, _)| name == SESSION) {
            call.headers.retain(|(_, value)| !value.is_empty());
            return Ok(call);
        }
        if !self.sessions.contains_key(profile) {
            let [hello, ready] = [
                json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": hello() }),
                json!({ "jsonrpc": "2.0", "method": "notifications/initialized" }),
            ]
            .map(|body| {
                self.with_who(Call::json("POST", "/mcp", &body), who).header("Accept", "application/json, text/event-stream")
            });
            let answer = self.client.send(&hello).await?;
            let Some(id) = answer.header("mcp-session-id").map(str::to_string) else { return Ok(call) };
            self.client.send(&ready.header(SESSION, id.clone())).await?;
            self.sessions.insert(profile, id);
        }
        Ok(call.header(SESSION, self.sessions[profile].clone()).header("MCP-Protocol-Version", MCP_PROTOCOL))
    }

    /// Sends a batch of telemetry with the key that may write everything.
    ///
    /// A release that knows OTLP under `/otlp` alone, or no gzip, or not every form of a number in JSON, gets the same request in
    /// the way it takes: a directory is to hold the whole scene, whoever wrote it.
    pub async fn ingest(&mut self, batch: &Batch) -> Result<Answer> {
        let key = self.vars.get("key:all").unwrap_or_default().to_string();
        if let (Some(path), true) = (batch.grpc, self.grpc_port != 0) {
            let mut headers =
                vec![("content-type".to_string(), "application/grpc".to_string()), ("x-seq-apikey".to_string(), key)];
            if batch.gzip {
                headers.push(("grpc-encoding".into(), "gzip".into()));
            }
            return grpc(self.grpc_port, path, &headers, batch.grpc_body()).await;
        }
        let mut call = Call::post(batch.path, batch.content_type, batch.http_body()).header("X-Seq-ApiKey", key.clone());
        if batch.gzip {
            call = call.header("Content-Encoding", "gzip");
        }
        let mut answer = self.client.send(&call).await?;
        if matches!(answer.status, 404 | 405) {
            call.path = format!("/otlp{}", batch.path);
            answer = self.client.send(&call).await?;
        }
        if let (400 | 415, Some(plain)) = (answer.status, &batch.plain) {
            let plain = Call::post(call.path, "application/x-protobuf", plain.clone()).header("X-Seq-ApiKey", key);
            answer = self.client.send(&plain).await?;
        }
        Ok(answer)
    }

    /// Asks one step and gives the answer as it came.
    pub async fn send(&mut self, step: &Step) -> Result<Answer> {
        match &step.what {
            What::Http(call) => {
                let call = self.with_who(self.vars.fill_call(call), step.who);
                let call = self.in_session(call, step.who).await?;
                self.client.send(&call).await
            }
            What::Grpc { path, headers, body } => {
                let mut headers: Vec<_> = headers.iter().map(|(n, v)| (n.clone(), self.vars.fill(v))).collect();
                if let Who::Key(name) = step.who {
                    headers.push(("x-seq-apikey".into(), self.vars.get(name).unwrap_or("none").into()));
                }
                grpc(self.grpc_port, path, &headers, body.clone()).await
            }
            What::Live { call, send, until } => {
                let call = self.with_who(self.vars.fill_call(call), step.who);
                let mut tail = self.client.tail(&call).await?;
                if tail.status == 200 {
                    // The tail reads from the moment it is opened; its first comment says that it is.
                    tail.read_until(Duration::from_secs(5), |read| !read.is_empty()).await?;
                    self.ingest(send).await?;
                    tail.read_until(Duration::from_secs(10), |read| holds(read, until.as_bytes())).await?;
                }
                Ok(Answer { status: tail.status, headers: tail.headers.clone(), body: std::mem::take(&mut tail.read) })
            }
            What::Sink { count, seconds } => {
                let end = tokio::time::Instant::now() + Duration::from_secs(*seconds);
                while self.sink.count() < *count && tokio::time::Instant::now() < end {
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
                // What comes too many is a difference as well.
                tokio::time::sleep(Duration::from_millis(300)).await;
                Ok(Answer { status: 200, headers: Vec::new(), body: format!("[{}]", self.sink.take().join(",")).into_bytes() })
            }
            What::Repeat { call, until, times } => {
                let call = self.with_who(self.vars.fill_call(call), step.who);
                let mut answer = self.client.send(&call).await?;
                for _ in 1..*times {
                    if answer.status == *until {
                        break;
                    }
                    answer = self.client.send(&call).await?;
                }
                Ok(answer)
            }
            What::Until { call, holds: text, seconds } => {
                let end = tokio::time::Instant::now() + Duration::from_secs(*seconds);
                loop {
                    let call = self.with_who(self.vars.fill_call(call), step.who);
                    let answer = self.client.send(&call).await?;
                    if holds(&answer.body, self.vars.fill(text).as_bytes()) {
                        // What was waited for may be the first of several that come together.
                        tokio::time::sleep(Duration::from_millis(500)).await;
                        return self.client.send(&call).await;
                    }
                    if tokio::time::Instant::now() > end {
                        return Ok(answer);
                    }
                    tokio::time::sleep(Duration::from_millis(200)).await;
                }
            }
        }
    }

    /// Asks one step, keeps what it says to keep, and gives the answer as it is compared.
    pub async fn ask(&mut self, step: &Step) -> Result<Answered> {
        let answer = self.send(step).await.with_context(|| format!("step «{}»", step.name))?;
        for capture in &step.captures {
            if let Some(value) = pick(&answer, capture) {
                if capture.made {
                    if value.len() < 6 {
                        bail!("step «{}»: {} is «{value}», too short to be told from other text", step.name, capture.name);
                    }
                    self.made.set(capture.name, &value);
                }
                let value = match capture.name.strip_prefix("ticks:") {
                    Some(_) => crate::time::Instant::parse(value.trim_end_matches('Z').trim_end_matches("+00:00"))
                        .context("a time")?
                        .ticks()
                        .to_string(),
                    None => value,
                };
                self.vars.set(capture.name, value);
            }
        }
        let mut made = self.made.clone();
        for name in ["sink", "sink-mail"] {
            made.set(name, format!("127.0.0.1:{}", self.vars.get(name).unwrap_or_default()));
        }
        made.set("self", format!("127.0.0.1:{}", self.port));
        made.set("self, in an address", format!("127.0.0.1%3A{}", self.port));
        let (asks, since) = (step.asks(), self.since);
        let seen = |answer: &Answer| Answered::new(&step.name, &asks, answer, &made, since);
        let answered = seen(&answer);
        if let Some(planter) = &mut self.planter {
            planter.plant(&answer, &answered, seen);
        }
        Ok(answered)
    }

    pub fn stop(mut self) -> Result<()> {
        self.server.take().expect("it runs").stop()
    }

    pub fn kill(mut self) -> Result<()> {
        self.server.take().expect("it runs").kill()
    }
}

fn holds(text: &[u8], what: &[u8]) -> bool {
    !what.is_empty() && text.windows(what.len()).any(|w| w == what)
}

/// A value of an answer, as text.
fn pick(answer: &Answer, capture: &Capture) -> Option<String> {
    if let Some(name) = capture.at.strip_prefix("header:") {
        // Of a cookie, what is sent back: its name and its value.
        return answer.header(name).map(|v| v.split(';').next().unwrap_or_default().to_string());
    }
    if capture.at == "cursor" {
        let text = answer.text();
        let (_, rest) = text.split_once("cursor=")?;
        return rest.split(|c: char| !c.is_ascii_alphanumeric() && c != '.').next().map(str::to_string);
    }
    if capture.at == "ref" {
        // An answer to the AI is a table in a text: the first cell under its column `ref`.
        let text = answer.text();
        let table = text.split_once("\\nref ")?.1;
        return table.split("\\n").nth(1)?.split(' ').next().map(str::to_string);
    }
    let body: Value = if answer.header("content-type").is_some_and(|t| t.starts_with("text/event-stream")) {
        let text = answer.text();
        Value::Array(text.lines().filter_map(|l| l.strip_prefix("data: ")).filter_map(|d| serde_json::from_str(d).ok()).collect())
    } else {
        serde_json::from_slice(&answer.body).ok()?
    };
    match body.pointer(capture.at)? {
        Value::String(s) => Some(s.clone()),
        Value::Null => None,
        other => Some(other.to_string()),
    }
}

/// Copies a directory with everything in it, over nothing.
pub fn copy_directory(from: &Path, to: &Path) -> Result<()> {
    std::fs::create_dir_all(to)?;
    for entry in std::fs::read_dir(from).with_context(|| from.display().to_string())? {
        let entry = entry?;
        let target = to.join(entry.file_name());
        if entry.file_type()?.is_dir() {
            copy_directory(&entry.path(), &target)?;
        } else {
            std::fs::copy(entry.path(), &target).with_context(|| entry.path().display().to_string())?;
        }
    }
    Ok(())
}

/// A directory of the bench's own, emptied of what the last run left. It removes only what carries the bench's mark. What comes
/// back is a whole path: a server runs in a directory of its own, and a part of one would mean another place to it.
pub fn fresh_directory(path: &Path) -> Result<PathBuf> {
    const MARK: &str = ".ameto-bench";
    let path = &std::path::absolute(path)?;
    if path.exists() {
        let empty = std::fs::read_dir(path)?.next().is_none();
        if !empty && !path.join(MARK).is_file() {
            bail!("{} is not a directory of the bench, and is not empty", path.display());
        }
        std::fs::remove_dir_all(path).with_context(|| path.display().to_string())?;
    }
    std::fs::create_dir_all(path)?;
    std::fs::write(path.join(MARK), "")?;
    Ok(path.to_path_buf())
}
