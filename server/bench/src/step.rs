//! One question to a server, and everything needed to ask it: who asks, the request, what of the answer is used later.

use serde_json::Value;

use crate::http::{Call, encode};
use crate::scene::Batch;

/// Who sends a request.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Who {
    Nobody,
    /// A user of the directory, signed in with their password: `admin`, `manager`, `viewer`, `blind`.
    User(&'static str),
    /// An API key, by the name of the variable that holds it.
    Key(&'static str),
    /// The key of an AI profile.
    Profile(&'static str),
}

pub const ADMIN: Who = Who::User("admin");
pub const MANAGER: Who = Who::User("manager");
/// Every view scope, and no more than a viewer's role.
pub const VIEWER: Who = Who::User("viewer");
/// A viewer with the Logs scope alone.
pub const LOGS_ONLY: Who = Who::User("logs-only");

/// Where a value of an answer goes, to be used by later steps as `«name»`.
#[derive(Clone, Debug)]
pub struct Capture {
    pub name: &'static str,
    /// A JSON pointer into the answer; into the array of its frames, where the answer is a stream; `header:<name>` for a header;
    /// `ref` and `cursor` for the first event of an answer to the AI and for what its next page is asked with.
    pub at: &'static str,
    /// The server made it up during this run, so it differs between two servers: every later answer shows it by its name.
    pub made: bool,
}

#[derive(Clone, Debug)]
pub enum What {
    Http(Call),
    Grpc {
        path: &'static str,
        headers: Vec<(String, String)>,
        body: Vec<u8>,
    },
    /// A live tail: opened, then `send` is posted with the key that writes, then it is read until `until` was seen.
    Live {
        call: Call,
        send: Batch,
        until: &'static str,
    },
    /// What the sink was sent since the last such step, once there are `count` requests of it.
    Sink {
        count: usize,
        seconds: u64,
    },
    /// Asks the same until a status comes, at most so many times; the last answer is the one that counts.
    Repeat {
        call: Call,
        until: u16,
        times: usize,
    },
    /// Asks again and again until the answer holds the text; that answer is the step's.
    Until {
        call: Call,
        holds: &'static str,
        seconds: u64,
    },
}

#[derive(Clone, Debug)]
pub struct Step {
    pub name: String,
    pub who: Who,
    pub what: What,
    pub captures: Vec<Capture>,
}

impl Step {
    pub fn new(name: impl Into<String>, who: Who, what: What) -> Self {
        Self { name: name.into(), who, what, captures: Vec::new() }
    }

    /// Takes a value both servers have from the same file, to ask about it later.
    #[must_use]
    pub fn take(mut self, name: &'static str, at: &'static str) -> Self {
        self.captures.push(Capture { name, at, made: false });
        self
    }

    /// Takes a value the server has just made up.
    #[must_use]
    pub fn made(mut self, name: &'static str, at: &'static str) -> Self {
        self.captures.push(Capture { name, at, made: true });
        self
    }

    #[must_use]
    pub fn header(mut self, name: &str, value: &str) -> Self {
        match &mut self.what {
            What::Http(call) | What::Live { call, .. } | What::Until { call, .. } | What::Repeat { call, .. } => {
                call.headers.push((name.into(), value.into()))
            }
            What::Grpc { headers, .. } => headers.push((name.into(), value.into())),
            What::Sink { .. } => unreachable!("the sink is not asked"),
        }
        self
    }

    /// The request in words: its method and path, as the list has them.
    pub fn asks(&self) -> String {
        match &self.what {
            What::Http(call) | What::Live { call, .. } | What::Until { call, .. } | What::Repeat { call, .. } => {
                format!("{} {}", call.method, call.path)
            }
            What::Grpc { path, .. } => format!("gRPC {path}"),
            What::Sink { .. } => "what the sink was sent".into(),
        }
    }
}

pub fn get(name: impl Into<String>, who: Who, path: impl Into<String>) -> Step {
    Step::new(name, who, What::Http(Call::get(path)))
}

pub fn delete(name: impl Into<String>, who: Who, path: impl Into<String>) -> Step {
    Step::new(name, who, What::Http(Call { method: "DELETE".into(), ..Call::get(path) }))
}

/// A request with a JSON body.
pub fn send(name: impl Into<String>, who: Who, method: &str, path: impl Into<String>, body: &Value) -> Step {
    Step::new(name, who, What::Http(Call::json(method, path, body)))
}

pub fn post(name: impl Into<String>, who: Who, path: impl Into<String>, body: &Value) -> Step {
    send(name, who, "POST", path, body)
}

/// A path with its query. The values are encoded, all but the `«names»` in them: these are put in, encoded, when it is sent.
pub fn q(path: &str, query: &[(&str, &str)]) -> String {
    let mut out = path.to_string();
    for (i, (name, value)) in query.iter().enumerate() {
        out.push(if i == 0 { '?' } else { '&' });
        out.push_str(name);
        out.push('=');
        let mut rest = *value;
        while let Some((before, after)) = rest.split_once('«') {
            let (name, tail) = after.split_once('»').expect("a name is closed");
            out.push_str(&encode(before));
            out.push_str(&format!("«{name}»"));
            rest = tail;
        }
        out.push_str(&encode(rest));
    }
    out
}

/// The values of a run, by their names.
#[derive(Clone, Default, Debug)]
pub struct Vars(pub std::collections::BTreeMap<String, String>);

impl Vars {
    pub fn set(&mut self, name: impl Into<String>, value: impl Into<String>) {
        self.0.insert(name.into(), value.into());
    }

    pub fn get(&self, name: &str) -> Option<&str> {
        self.0.get(name).map(String::as_str)
    }

    /// Puts the values in. A name without one goes as an id nothing has, so that the step is still asked: an old release that
    /// did not make the thing is asked about one it does not have.
    pub fn fill(&self, text: &str) -> String {
        self.fill_as(text, str::to_string)
    }

    fn fill_as(&self, text: &str, form: impl Fn(&str) -> String) -> String {
        let mut out = String::with_capacity(text.len());
        let mut rest = text;
        while let Some((before, after)) = rest.split_once('«') {
            let Some((name, tail)) = after.split_once('»') else { break };
            out.push_str(before);
            out.push_str(&form(self.get(name).unwrap_or("none")));
            rest = tail;
        }
        out.push_str(rest);
        out
    }

    pub fn fill_call(&self, call: &Call) -> Call {
        Call {
            method: call.method.clone(),
            path: self.fill_as(&call.path, encode),
            headers: call.headers.iter().map(|(n, v)| (n.clone(), self.fill(v))).collect(),
            body: match std::str::from_utf8(&call.body) {
                Ok(text) if text.contains('«') => self.fill(text).into_bytes(),
                _ => call.body.clone(),
            },
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_query_keeps_the_names_to_be_filled() {
        let path = q("/api/events", &[("filter", "@tr = '«trace»' and a = 'ж'"), ("count", "3")]);
        assert_eq!(path, "/api/events?filter=%40tr%20%3D%20%27«trace»%27%20and%20a%20%3D%20%27%D0%B6%27&count=3");
        let mut vars = Vars::default();
        vars.set("trace", "abc");
        assert!(vars.fill(&path).contains("%27abc%27"));
        assert_eq!(vars.fill("/x/«other»/y"), "/x/none/y");
        vars.set("t", "2026-11-02T00:00:00+00:00");
        assert_eq!(vars.fill_call(&Call::get("/x?t=«t»")).path, "/x?t=2026-11-02T00%3A00%3A00%2B00%3A00");
    }
}
