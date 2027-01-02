//! Where the servers of the bench send what they send: a web server and a mail server that take everything and keep it.
//!
//! It is their proxy as well. A server that asks the network for something is answered `502` here, so no run ever leaves the
//! machine, and two runs do not differ by what a site answered.

use std::sync::{Arc, Mutex};

use anyhow::Result;
use base64::Engine;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};

/// What came, each as a JSON object: the request line, the headers that were meant, the body.
type Kept = Arc<Mutex<Vec<String>>>;

/// A body that is JSON stays as it was written, for it is compared as it was written; any other is a text.
fn keep(kept: &Kept, line: &str, headers: &[String], body: &[u8]) {
    let body = match serde_json::from_slice::<serde_json::Value>(body) {
        Ok(_) => String::from_utf8_lossy(body).into_owned(),
        Err(_) => serde_json::json!(String::from_utf8_lossy(body)).to_string(),
    };
    let text = format!("{{\"line\":{},\"headers\":{},\"body\":{body}}}", serde_json::json!(line), serde_json::json!(headers));
    kept.lock().expect("nobody panics with it").push(text);
}

pub struct Sink {
    kept: Kept,
    tasks: Vec<tokio::task::JoinHandle<()>>,
}

impl Sink {
    /// Listens for HTTP on `port` and for mail on the next one.
    pub async fn open(port: u16) -> Result<Self> {
        let kept = Kept::default();
        let web = listen(port).await?;
        let mail = listen(port + 1).await?;
        let (a, b) = (kept.clone(), kept.clone());
        let tasks = vec![
            tokio::spawn(async move {
                while let Ok((stream, _)) = web.accept().await {
                    let kept = a.clone();
                    tokio::spawn(async move { drop(answer_web(stream, &kept).await) });
                }
            }),
            tokio::spawn(async move {
                while let Ok((stream, _)) = mail.accept().await {
                    let kept = b.clone();
                    tokio::spawn(async move { drop(answer_mail(stream, &kept).await) });
                }
            }),
        ];
        Ok(Self { kept, tasks })
    }

    pub fn count(&self) -> usize {
        self.kept.lock().expect("nobody panics with it").len()
    }

    /// Everything that came since the last call, sorted: channels are sent to side by side, in no order.
    pub fn take(&self) -> Vec<String> {
        let mut all = std::mem::take(&mut *self.kept.lock().expect("nobody panics with it"));
        all.sort();
        all
    }
}

/// The sink of the run before lets go of its port a moment after it is dropped.
async fn listen(port: u16) -> Result<TcpListener> {
    for _ in 0..50 {
        if let Ok(listener) = TcpListener::bind(("127.0.0.1", port)).await {
            return Ok(listener);
        }
        tokio::time::sleep(std::time::Duration::from_millis(100)).await;
    }
    Ok(TcpListener::bind(("127.0.0.1", port)).await?)
}

impl Drop for Sink {
    fn drop(&mut self) {
        self.tasks.iter().for_each(tokio::task::JoinHandle::abort);
    }
}

async fn answer_web(stream: TcpStream, kept: &Kept) -> Result<()> {
    let mut stream = BufReader::new(stream);
    loop {
        let mut head = Vec::new();
        loop {
            let mut line = String::new();
            if stream.read_line(&mut line).await? == 0 {
                return Ok(());
            }
            if line == "\r\n" {
                break;
            }
            head.push(line.trim_end().to_string());
        }
        let Some(first) = head.first().cloned() else { return Ok(()) };
        if first.starts_with("CONNECT ") || first.contains(" http://") {
            stream.write_all(b"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").await?;
            return Ok(());
        }
        let header = |name: &str| {
            head[1..]
                .iter()
                .filter_map(|l| l.split_once(':'))
                .find(|(n, _)| n.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.trim().to_string())
        };
        if header("Expect").is_some_and(|v| v.eq_ignore_ascii_case("100-continue")) {
            stream.write_all(b"HTTP/1.1 100 Continue\r\n\r\n").await?;
        }
        let body = if header("Transfer-Encoding").is_some_and(|v| v.eq_ignore_ascii_case("chunked")) {
            read_chunks(&mut stream).await?
        } else {
            let mut body = vec![0; header("Content-Length").map_or(Ok(0), |v| v.parse())?];
            stream.read_exact(&mut body).await?;
            body
        };
        let mut meant: Vec<String> = head[1..]
            .iter()
            .filter(|l| {
                let name = l.split(':').next().unwrap_or_default().to_ascii_lowercase();
                // Where it was sent and how it was framed is the client library's, not the notification's.
                !matches!(
                    name.as_str(),
                    "host" | "content-length" | "transfer-encoding" | "connection" | "expect" | "traceparent"
                )
            })
            .cloned()
            .collect();
        meant.sort();
        keep(kept, &first, &meant, &body);
        let (status, answer) = if first.contains("/refuses") {
            ("400 Bad Request", r#"{"error":"no"}"#)
        } else {
            ("200 OK", r#"{"access_token":"token-of-the-sink","ok":true}"#)
        };
        let answer = format!(
            "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nX-Ticket: T-17\r\nContent-Length: {}\r\n\r\n{answer}",
            answer.len()
        );
        stream.write_all(answer.as_bytes()).await?;
    }
}

async fn read_chunks(stream: &mut BufReader<TcpStream>) -> Result<Vec<u8>> {
    let mut body = Vec::new();
    loop {
        let mut line = String::new();
        stream.read_line(&mut line).await?;
        let size = usize::from_str_radix(line.trim().split(';').next().unwrap_or_default(), 16)?;
        let mut chunk = vec![0; size + 2];
        stream.read_exact(&mut chunk).await?;
        if size == 0 {
            return Ok(body);
        }
        body.extend_from_slice(&chunk[..size]);
    }
}

async fn answer_mail(stream: TcpStream, kept: &Kept) -> Result<()> {
    let mut stream = BufReader::new(stream);
    stream.write_all(b"220 sink\r\n").await?;
    let mut mail = String::new();
    loop {
        let mut line = String::new();
        if stream.read_line(&mut line).await? == 0 {
            return Ok(());
        }
        let command = line.trim_end().to_string();
        let verb = command.split(' ').next().unwrap_or_default().to_ascii_uppercase();
        let answer: &[u8] = match verb.as_str() {
            "EHLO" | "HELO" => b"250 sink\r\n",
            "QUIT" => b"221 bye\r\n",
            "DATA" => {
                stream.write_all(b"354 go on\r\n").await?;
                loop {
                    let mut line = String::new();
                    if stream.read_line(&mut line).await? == 0 || line == ".\r\n" {
                        break;
                    }
                    mail.push_str(&line.replace("\r\n", "\n"));
                }
                let (head, body) = mail.split_once("\n\n").unwrap_or((&mail, ""));
                let body =
                    base64::engine::general_purpose::STANDARD.decode(body.replace('\n', "")).unwrap_or_else(|_| body.into());
                let head: Vec<String> = head.replace("\n ", " ").lines().map(str::to_string).collect();
                keep(kept, "MAIL", &head, &body);
                mail.clear();
                b"250 taken\r\n"
            }
            _ => {
                if matches!(verb.as_str(), "MAIL" | "RCPT") {
                    mail.push_str(&command);
                    mail.push('\n');
                }
                b"250 ok\r\n"
            }
        };
        stream.write_all(answer).await?;
        if verb == "QUIT" {
            return Ok(());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::http::{Call, Client};

    #[tokio::test]
    async fn it_keeps_what_it_is_sent_and_is_no_way_out() {
        let sink = Sink::open(18_790).await.unwrap();
        let mut client = Client::new(18_790);
        let answer = client.send(&Call::post("/hook", "text/plain", "b")).await.unwrap();
        assert_eq!((answer.status, answer.header("x-ticket")), (200, Some("T-17")));
        assert_eq!(client.send(&Call::post("/refuses", "text/plain", "a")).await.unwrap().status, 400);
        let kept = sink.take();
        let of = |path: &str, body: &str| {
            format!(r#"{{"line":"POST /{path} HTTP/1.1","headers":["content-type: text/plain"],"body":"{body}"}}"#)
        };
        assert_eq!(kept, [of("hook", "b"), of("refuses", "a")]);

        let mut stream = TcpStream::connect(("127.0.0.1", 18_790)).await.unwrap();
        stream.write_all(b"CONNECT api.github.com:443 HTTP/1.1\r\nHost: api.github.com\r\n\r\n").await.unwrap();
        let mut answer = String::new();
        stream.read_to_string(&mut answer).await.unwrap();
        assert!(answer.starts_with("HTTP/1.1 502"));
        assert_eq!(sink.count(), 0);
    }
}
