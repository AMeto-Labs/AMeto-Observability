//! A plain HTTP client: one connection, one request at a time, and the answer as it came.
//!
//! Nothing is followed, retried or decoded here: what the server sent is what the comparison sees.

use std::time::Duration;

use anyhow::{Context, Result, bail};
use bytes::Bytes;
use http_body_util::{BodyExt, Full};
use hyper::body::Incoming;
use hyper::client::conn::{http1, http2};
use hyper::{Method, Request};
use hyper_util::rt::{TokioExecutor, TokioIo};
use tokio::net::TcpStream;

/// The longest the bench waits for one whole answer. A search of the server has a minute of its own.
const ANSWER: Duration = Duration::from_secs(40);

/// An answer: its status, its headers in the order they came, and the bytes of its body.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Answer {
    pub status: u16,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl Answer {
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(n, _)| n.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }

    pub fn is_success(&self) -> bool {
        (200..300).contains(&self.status)
    }

    pub fn text(&self) -> String {
        String::from_utf8_lossy(&self.body).into_owned()
    }

    pub fn json(&self) -> Result<serde_json::Value> {
        serde_json::from_slice(&self.body).with_context(|| format!("{} answered no JSON: {}", self.status, short(&self.text())))
    }
}

/// The first 300 characters of a text, for a message.
pub fn short(text: &str) -> String {
    let mut cut: String = text.chars().take(300).collect();
    if cut.len() < text.len() {
        cut.push('…');
    }
    cut
}

/// A request to be sent. The path holds its query, encoded.
#[derive(Clone, Debug, Default)]
pub struct Call {
    pub method: String,
    pub path: String,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl Call {
    pub fn get(path: impl Into<String>) -> Self {
        Self { method: "GET".into(), path: path.into(), ..Self::default() }
    }

    pub fn post(path: impl Into<String>, content_type: &str, body: impl Into<Vec<u8>>) -> Self {
        Self {
            method: "POST".into(),
            path: path.into(),
            headers: vec![("Content-Type".into(), content_type.into())],
            body: body.into(),
        }
    }

    pub fn json(method: &str, path: impl Into<String>, body: &serde_json::Value) -> Self {
        Self { method: method.into(), ..Self::post(path, "application/json", body.to_string()) }
    }

    #[must_use]
    pub fn header(mut self, name: &str, value: impl Into<String>) -> Self {
        self.headers.push((name.into(), value.into()));
        self
    }

    #[must_use]
    pub fn bearer(self, token: &str) -> Self {
        self.header("Authorization", format!("Bearer {token}"))
    }

    pub fn header_is_set(&self, name: &str) -> bool {
        self.headers.iter().any(|(n, _)| n.eq_ignore_ascii_case(name))
    }

    fn build(&self, host: &str) -> Result<Request<Full<Bytes>>> {
        let mut request =
            Request::builder().method(Method::from_bytes(self.method.as_bytes())?).uri(&self.path).header("Host", host);
        for (name, value) in &self.headers {
            request = request.header(name, value);
        }
        // hyper leaves a request with no body without a length, and Kestrel then reads a POST as one with no body at all.
        if self.body.is_empty() && !matches!(self.method.as_str(), "GET" | "HEAD") {
            request = request.header("Content-Length", "0");
        }
        request.body(Full::new(Bytes::from(self.body.clone()))).with_context(|| format!("{} {}", self.method, self.path))
    }
}

/// A server by its port on this machine, and the connection kept open to it.
pub struct Client {
    port: u16,
    connection: Option<http1::SendRequest<Full<Bytes>>>,
}

impl Client {
    pub fn new(port: u16) -> Self {
        Self { port, connection: None }
    }

    fn host(&self) -> String {
        format!("127.0.0.1:{}", self.port)
    }

    async fn connect(&self) -> Result<http1::SendRequest<Full<Bytes>>> {
        let stream = TcpStream::connect(("127.0.0.1", self.port)).await?;
        stream.set_nodelay(true)?;
        let (sender, connection) = http1::Builder::new().handshake(TokioIo::new(stream)).await?;
        tokio::spawn(async move {
            // Its end is seen by the next request, which opens another.
            let _ = connection.await;
        });
        Ok(sender)
    }

    /// Sends one request and returns the answer's head, with the body still to be read.
    async fn open(&mut self, call: &Call) -> Result<hyper::Response<Incoming>> {
        let request = call.build(&self.host())?;
        if self.connection.as_ref().is_none_or(|c| c.is_closed()) {
            self.connection = Some(self.connect().await?);
        }
        let connection = self.connection.as_mut().expect("just set");
        connection.ready().await?;
        Ok(connection.send_request(request).await?)
    }

    /// Sends one request and reads the whole answer.
    pub async fn send(&mut self, call: &Call) -> Result<Answer> {
        let whole = async {
            let response = self.open(call).await?;
            let (head, body) = response.into_parts();
            let body = body.collect().await?.to_bytes().to_vec();
            anyhow::Ok(Answer { status: head.status.as_u16(), headers: headers_of(&head.headers), body })
        };
        let result = match tokio::time::timeout(ANSWER, whole).await {
            Ok(result) => result,
            Err(_) => Err(anyhow::anyhow!("no whole answer within {} s", ANSWER.as_secs())),
        };
        // A server that says it closes the connection may be a moment late in doing so.
        if result.as_ref().map_or(true, |a| a.header("connection").is_some_and(|c| c.eq_ignore_ascii_case("close"))) {
            self.connection = None;
        }
        result.with_context(|| format!("{} {}", call.method, short(&call.path)))
    }

    /// Opens an answer that has no end of its own (a live tail) on a connection of its own.
    pub async fn tail(&self, call: &Call) -> Result<Tail> {
        let mut own = Client::new(self.port);
        let response = tokio::time::timeout(ANSWER, own.open(call)).await.context("no answer to a live request")??;
        let (head, body) = response.into_parts();
        Ok(Tail { _connection: own, status: head.status.as_u16(), headers: headers_of(&head.headers), body, read: Vec::new() })
    }
}

/// An answer that is read while it is being written.
pub struct Tail {
    _connection: Client,
    pub status: u16,
    pub headers: Vec<(String, String)>,
    body: Incoming,
    pub read: Vec<u8>,
}

impl Tail {
    /// Reads on until what came satisfies `enough`, or the time is over (`false`).
    pub async fn read_until(&mut self, limit: Duration, enough: impl Fn(&[u8]) -> bool) -> Result<bool> {
        let end = tokio::time::Instant::now() + limit;
        while !enough(&self.read) {
            match tokio::time::timeout_at(end, self.body.frame()).await {
                Err(_) => return Ok(false),
                Ok(None) => return Ok(enough(&self.read)),
                Ok(Some(frame)) => {
                    if let Some(data) = frame?.data_ref() {
                        self.read.extend_from_slice(data);
                    }
                }
            }
        }
        Ok(true)
    }
}

fn headers_of(map: &hyper::HeaderMap) -> Vec<(String, String)> {
    map.iter().map(|(name, value)| (name.to_string(), String::from_utf8_lossy(value.as_bytes()).into_owned())).collect()
}

/// One unary call over HTTP/2 without TLS, as an OTLP exporter makes it: the answer's status, headers, trailers (marked
/// `trailer:`) and body.
pub async fn grpc(port: u16, path: &str, headers: &[(String, String)], body: Vec<u8>) -> Result<Answer> {
    let call = async {
        let stream = TcpStream::connect(("127.0.0.1", port)).await?;
        stream.set_nodelay(true)?;
        let (mut sender, connection) = http2::Builder::new(TokioExecutor::new()).handshake(TokioIo::new(stream)).await?;
        let driver = tokio::spawn(async move {
            let _ = connection.await;
        });
        let mut request =
            Request::builder().method(Method::POST).uri(format!("http://127.0.0.1:{port}{path}")).header("te", "trailers");
        for (name, value) in headers {
            request = request.header(name, value);
        }
        let response = sender.send_request(request.body(Full::new(Bytes::from(body)))?).await?;
        let (head, body) = response.into_parts();
        let collected = body.collect().await?;
        let mut all = headers_of(&head.headers);
        if let Some(trailers) = collected.trailers() {
            all.extend(headers_of(trailers).into_iter().map(|(n, v)| (format!("trailer:{n}"), v)));
        }
        let answer = Answer { status: head.status.as_u16(), headers: all, body: collected.to_bytes().to_vec() };
        drop(sender);
        driver.abort();
        anyhow::Ok(answer)
    };
    match tokio::time::timeout(ANSWER, call).await {
        Ok(result) => result.with_context(|| format!("gRPC {path}")),
        Err(_) => bail!("gRPC {path}: no answer"),
    }
}

/// A gRPC frame: one byte that says whether it is compressed, four of length, the message.
pub fn grpc_frame(message: &[u8], compressed: bool) -> Vec<u8> {
    let mut frame = Vec::with_capacity(message.len() + 5);
    frame.push(u8::from(compressed));
    frame.extend_from_slice(&u32::try_from(message.len()).expect("a message of less than 4 GB").to_be_bytes());
    frame.extend_from_slice(message);
    frame
}

/// Percent-encodes what goes into a query or a segment of a path: everything but the unreserved characters.
pub fn encode(text: &str) -> String {
    use std::fmt::Write;
    let mut out = String::with_capacity(text.len());
    for &b in text.as_bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~') {
            out.push(b as char);
        } else {
            write!(out, "%{b:02X}").expect("a String takes everything");
        }
    }
    out
}

pub fn gzip(bytes: &[u8]) -> Vec<u8> {
    use std::io::Write;
    // No time stamp and no name in the header: the same bytes give the same bytes.
    let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::new(6));
    encoder.write_all(bytes).and_then(|()| encoder.finish()).expect("a Vec takes everything")
}

pub fn gunzip(bytes: &[u8]) -> Result<Vec<u8>> {
    use std::io::Read;
    let mut out = Vec::new();
    flate2::read::MultiGzDecoder::new(bytes).read_to_end(&mut out)?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_query_value_is_encoded_byte_by_byte() {
        assert_eq!(encode("@l = 'Ошибка' & a+b"), "%40l%20%3D%20%27%D0%9E%D1%88%D0%B8%D0%B1%D0%BA%D0%B0%27%20%26%20a%2Bb");
    }

    #[test]
    fn gzip_is_repeatable_and_comes_back() {
        let text = b"the same bytes, twice".repeat(50);
        assert_eq!(gzip(&text), gzip(&text));
        assert_eq!(gunzip(&gzip(&text)).unwrap(), text);
    }

    #[test]
    fn a_grpc_frame_has_its_length_in_front() {
        assert_eq!(grpc_frame(b"abc", false), [0, 0, 0, 0, 3, b'a', b'b', b'c']);
        assert_eq!(grpc_frame(b"", true), [1, 0, 0, 0, 0]);
    }
}
