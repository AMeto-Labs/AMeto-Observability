//! Answers as they are compared and kept: masked, with what the server made up shown by its name.

use std::io::Read;
use std::path::Path;

use anyhow::{Context, Result};
use base64::Engine;
use serde_json::{Value, json};

use crate::http::{Answer, short};
use crate::mask::{Asked, HEADERS, mask_header, mask_json};
use crate::step::Vars;
use crate::time::Instant;

/// One answer, ready to be compared.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Answered {
    pub name: String,
    /// The method and the path, as the list of requests has them.
    pub asks: String,
    pub status: u16,
    /// Sorted by name.
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl Answered {
    /// `since` is the moment the run began.
    pub fn new(name: &str, asks: &str, answer: &Answer, made: &Vars, since: Instant) -> Self {
        let asked = Asked { step: name, request: asks, since };
        let mut headers: Vec<(String, String)> = answer
            .headers
            .iter()
            .map(|(n, v)| (n.to_ascii_lowercase(), v.clone()))
            .filter(|(n, _)| !HEADERS.iter().any(|(h, _)| h == n))
            .map(|(n, v)| {
                let value = mask_header(&n, &v, asked);
                (n, String::from_utf8_lossy(&by_name(value.as_bytes(), made)).into_owned())
            })
            .collect();
        headers.sort();
        let body = if answer.header("content-type").is_some_and(|t| t.starts_with("text/event-stream")) {
            let lines = answer.body.split_inclusive(|&b| b == b'\n').map(|line| match line.strip_prefix(b"data: ") {
                Some(data) => [b"data: ", mask_json(data, asked).as_slice()].concat(),
                None => line.to_vec(),
            });
            // A comment keeps a silent connection open, as often as it takes.
            lines.filter(|l| !l.starts_with(b": keepalive")).collect::<Vec<_>>().concat()
        } else {
            mask_json(&answer.body, asked)
        };
        Self { name: name.into(), asks: asks.into(), status: answer.status, headers, body: by_name(&body, made) }
    }

    fn to_json(&self) -> Value {
        let body = match std::str::from_utf8(&self.body) {
            Ok(text) => json!(text),
            Err(_) => json!({ "base64": base64::engine::general_purpose::STANDARD.encode(&self.body) }),
        };
        json!({ "name": self.name, "asks": self.asks, "status": self.status, "headers": self.headers, "body": body })
    }

    fn from_json(value: &Value) -> Option<Self> {
        let text = |v: &Value| v.as_str().map(str::to_string);
        Some(Self {
            name: text(&value["name"])?,
            asks: text(&value["asks"])?,
            status: u16::try_from(value["status"].as_u64()?).ok()?,
            headers: value["headers"].as_array()?.iter().map(|h| Some((text(&h[0])?, text(&h[1])?))).collect::<Option<_>>()?,
            body: match &value["body"] {
                Value::String(s) => s.clone().into_bytes(),
                v => base64::engine::general_purpose::STANDARD.decode(v["base64"].as_str()?).ok()?,
            },
        })
    }
}

/// Every value the server made up, by its name, the longest first: one may hold another.
fn by_name(text: &[u8], made: &Vars) -> Vec<u8> {
    let mut values: Vec<(&String, &String)> = made.0.iter().filter(|(_, v)| !v.is_empty()).collect();
    values.sort_by_key(|(name, v)| (std::cmp::Reverse(v.len()), (*name).clone()));
    let mut text = text.to_vec();
    for (name, value) in values {
        text = replace(&text, value.as_bytes(), format!("«{name}»").as_bytes());
    }
    text
}

fn replace(text: &[u8], what: &[u8], with: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(text.len());
    let mut at = 0;
    while at < text.len() {
        if text[at..].starts_with(what) {
            out.extend_from_slice(with);
            at += what.len();
        } else {
            out.push(text[at]);
            at += 1;
        }
    }
    out
}

/// Writes answers as gzipped JSON, one answer a line.
pub fn save(path: &Path, answers: &[Answered]) -> Result<()> {
    let text: String = answers.iter().map(|a| a.to_json().to_string() + "\n").collect();
    std::fs::write(path, crate::http::gzip(text.as_bytes())).with_context(|| path.display().to_string())
}

pub fn load(path: &Path) -> Result<Vec<Answered>> {
    let bytes = std::fs::read(path).with_context(|| path.display().to_string())?;
    let mut text = String::new();
    flate2::read::GzDecoder::new(bytes.as_slice()).read_to_string(&mut text)?;
    text.lines()
        .map(|line| Answered::from_json(&serde_json::from_str(line)?).with_context(|| format!("no answer: {}", short(line))))
        .collect()
}

/// One place where two lists of answers do not agree.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Difference {
    pub step: String,
    pub asks: String,
    pub what: String,
}

pub fn compare(a: &[Answered], b: &[Answered]) -> Vec<Difference> {
    let mut all = Vec::new();
    for x in a {
        let mut differ = |what: String| all.push(Difference { step: x.name.clone(), asks: x.asks.clone(), what });
        let Some(y) = b.iter().find(|y| y.name == x.name) else {
            differ("the second list has no such answer".into());
            continue;
        };
        if x.status != y.status {
            differ(format!("status {} / {}", x.status, y.status));
        }
        for (name, value) in &x.headers {
            match y.headers.iter().find(|(n, _)| n == name) {
                None => differ(format!("header {name}: {value} / absent")),
                Some((_, other)) if x.headers.iter().filter(|(n, _)| n == name).count() == 1 && other != value => {
                    differ(format!("header {name}: {value} / {other}"));
                }
                _ => {}
            }
        }
        for (name, value) in y.headers.iter().filter(|(n, _)| !x.headers.iter().any(|(m, _)| m == n)) {
            differ(format!("header {name}: absent / {value}"));
        }
        if x.body != y.body {
            differ(first_difference(&x.body, &y.body));
        }
    }
    for y in b.iter().filter(|y| !a.iter().any(|x| x.name == y.name)) {
        all.push(Difference { step: y.name.clone(), asks: y.asks.clone(), what: "the first list has no such answer".into() });
    }
    all
}

/// The place where two bodies part, with what stands around it in each.
fn first_difference(a: &[u8], b: &[u8]) -> String {
    let at = a.iter().zip(b).position(|(x, y)| x != y).unwrap_or(a.len().min(b.len()));
    let around = |t: &[u8]| {
        let from = at.saturating_sub(60);
        String::from_utf8_lossy(&t[from.min(t.len())..(at + 90).min(t.len())]).replace('\n', "⏎")
    };
    format!("body, from byte {at} ({} / {} bytes)\n      A …{}…\n      B …{}…", a.len(), b.len(), around(a), around(b))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn answer(body: &str) -> Answer {
        Answer {
            status: 200,
            headers: vec![
                ("Content-Type".into(), "application/json".into()),
                ("Date".into(), "now".into()),
                ("X-Id".into(), "ab12cd34".into()),
            ],
            body: body.as_bytes().to_vec(),
        }
    }

    #[test]
    fn what_the_server_made_up_is_shown_by_its_name() {
        let mut made = Vars::default();
        made.set("rule", "ab12cd34");
        let one = Answered::new("x", "GET /api/alerts/«rule»", &answer(r#"{"id":"ab12cd34"}"#), &made, Instant(0));
        assert_eq!(one.body, "{\"id\":\"«rule»\"}".as_bytes());
        assert_eq!(one.headers, [("content-type".into(), "application/json".into()), ("x-id".into(), "«rule»".to_string())]);
    }

    #[test]
    fn answers_come_back_from_the_file_they_were_saved_in() {
        let mut one = Answered::new("x", "GET /", &answer("{\"a\":1}\n"), &Vars::default(), Instant(0));
        let other = one.clone();
        one.body = vec![0xff, 0, 1];
        one.name = "bytes".into();
        let path = std::env::temp_dir().join(format!("ameto-bench-answers-{}.gz", std::process::id()));
        save(&path, &[one.clone(), other.clone()]).unwrap();
        let back = load(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert_eq!(back, [one, other]);
    }
}
