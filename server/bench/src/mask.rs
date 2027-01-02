//! What may differ between two servers, and nothing else.
//!
//! The list is [`MASKS`], in a file of its own: a route, a place in its answer, what stands there, and why two equal servers do not agree on it. The
//! rest of an answer is compared byte by byte: the scanner here cuts the value out of the text as it was written, so the order
//! of the fields, the form of every number and every escape stay in the comparison.

/// What stands in a masked place. The kind is checked: a value of another kind stays as it is, and is a difference.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    /// A moment not before the run began: a text in ISO 8601. The way it says UTC (`Z` or `+00:00`) is kept,
    /// and a fraction of more than seven digits, which .NET never writes. An earlier moment is the directory's and is compared.
    Time,
    /// The same as milliseconds since 1970.
    Millis,
    /// Every moment not before the run began inside a longer text: `2027-01-02 10:20:30`, `2027-01-02 10:20 UTC` or
    /// `2 Jan 2027 10:20:30`.
    Times,
    /// Every `[1f0c2a9b]` inside a longer text: the beginning of an id, as the AI is shown it.
    ShortIds,
    /// In `cursor=…`, inside a longer text, the part that says when the page before was asked for.
    Cursor,
    /// A number of any size.
    Number,
    /// A text of any length.
    Text,
    /// A sum, compared by its first twelve digits: the last ones depend on the order it was taken in. That it is written with as
    /// few digits as its value needs is still looked at, and a number of no more than twelve is compared as it is.
    Sum,
    /// A list that is a set: its elements are compared in an order of their own.
    Unordered,
}

pub struct Mask {
    /// The method and the route, `{…}` and `*` standing for one segment; or `step: <beginning>`, the steps whose names begin so.
    pub route: &'static str,
    /// Fields from the top, split by dots; `*` is any one field or element, `**` any number of them, `.` the whole answer.
    /// `header:<name>` is a header, `header:<name>?<parameter>` a parameter of the address in it.
    pub at: &'static str,
    pub kind: Kind,
    pub why: &'static str,
}

use crate::masks::MASKS;
use crate::time::{HOUR, Instant, MINUTE, SECOND};

/// Headers that are never compared, in any answer.
pub const HEADERS: [(&str, &str); 6] = [
    ("date", "the time of the answer"),
    ("server", "the name of the web server library"),
    ("transfer-encoding", "how the body was framed: the body is compared, not its pieces"),
    ("content-length", "as transfer-encoding: one of the two is sent, and which is the library's choice"),
    ("connection", "as transfer-encoding"),
    ("keep-alive", "as transfer-encoding"),
];

/// Requests that look like one of a route with a name in it, and have a route of their own.
const OWN_ROUTES: [&str; 3] = ["GET /api/metrics/names", "GET /api/metrics/catalog", "GET /api/metrics/stats"];

pub const fn mask(route: &'static str, at: &'static str, kind: Kind, why: &'static str) -> Mask {
    Mask { route, at, kind, why }
}

impl Mask {
    fn is_of(&self, step: &str, request: &str) -> bool {
        match self.route.strip_prefix("step: ") {
            Some(beginning) => step.starts_with(beginning),
            // As in the router of the server, a route of its own goes before one with a name in that place.
            None if self.route.contains('{') && OWN_ROUTES.contains(&request.split('?').next().unwrap_or_default()) => false,
            None => route_matches(self.route, request),
        }
    }
}

/// Whether a request, `GET /api/x/1?y=2`, is one of a route, `GET /api/x/{id}`.
pub fn route_matches(route: &str, request: &str) -> bool {
    let request = request.split('?').next().unwrap_or_default();
    let (mut a, mut b) = (route.split(['/', ' ']), request.split(['/', ' ']));
    loop {
        match (a.next(), b.next()) {
            (None, None) => return true,
            (Some(r), Some(p)) if r == p || (!p.is_empty() && (r == "*" || r.starts_with('{'))) => {}
            _ => return false,
        }
    }
}

/// Which masks an answer gets.
#[derive(Clone, Copy)]
pub struct Asked<'a> {
    pub step: &'a str,
    /// The method and the path.
    pub request: &'a str,
    /// When the run began.
    pub since: Instant,
}

/// Puts a mark in the place of every value of `text` the masks name. `text` is one JSON document, or anything at all: what is no
/// JSON comes back as it is.
pub fn mask_json(text: &[u8], asked: Asked) -> Vec<u8> {
    let patterns: Vec<(Vec<&str>, Kind)> = MASKS
        .iter()
        .filter(|m| m.is_of(asked.step, asked.request) && !m.at.starts_with("header:"))
        .map(|m| (if m.at == "." { Vec::new() } else { m.at.split('.').collect() }, m.kind))
        .collect();
    scan(text, &patterns, asked.since).unwrap_or_else(|| text.to_vec())
}

fn scan(text: &[u8], patterns: &[(Vec<&str>, Kind)], since: Instant) -> Option<Vec<u8>> {
    let mut scanner = Scanner { text, at: 0, out: Vec::with_capacity(text.len()), path: Vec::new(), patterns, since };
    if patterns.is_empty() {
        return None;
    }
    scanner.value()?;
    let rest = scanner.at;
    scanner.out.extend_from_slice(&text[rest..]);
    Some(scanner.out)
}

/// The value of a header as it is compared.
pub fn mask_header(name: &str, value: &str, asked: Asked) -> String {
    let mut value = value.to_string();
    for mask in MASKS.iter().filter(|m| m.is_of(asked.step, asked.request)) {
        let Some(header) = mask.at.strip_prefix("header:") else { continue };
        let (header, parameter) = header.split_once('?').map_or((header, None), |(h, p)| (h, Some(p)));
        if !header.eq_ignore_ascii_case(name) {
            continue;
        }
        value = match (parameter, mask.kind) {
            (Some(parameter), _) => without_parameter(&value, parameter),
            (None, Kind::Times) => without_times(&value, asked.since),
            (None, _) => "«text»".to_string(),
        };
    }
    value
}

/// The address with «text» in the place of one parameter.
fn without_parameter(address: &str, name: &str) -> String {
    let Some((path, query)) = address.split_once('?') else { return address.to_string() };
    let query: Vec<String> = query
        .split('&')
        .map(|p| if p.split('=').next() == Some(name) { format!("{name}=«text»") } else { p.to_string() })
        .collect();
    format!("{path}?{}", query.join("&"))
}

struct Scanner<'a> {
    text: &'a [u8],
    at: usize,
    out: Vec<u8>,
    path: Vec<String>,
    patterns: &'a [(Vec<&'a str>, Kind)],
    since: Instant,
}

impl Scanner<'_> {
    fn space(&mut self) {
        while self.text.get(self.at).is_some_and(u8::is_ascii_whitespace) {
            self.out.push(self.text[self.at]);
            self.at += 1;
        }
    }

    fn take(&mut self, byte: u8) -> Option<()> {
        (self.text.get(self.at) == Some(&byte)).then(|| {
            self.out.push(byte);
            self.at += 1;
        })
    }

    /// The end of the string that begins at `at`.
    fn string_end(&self, at: usize) -> Option<usize> {
        if self.text.get(at) != Some(&b'"') {
            return None;
        }
        let mut i = at + 1;
        loop {
            match self.text.get(i)? {
                b'"' => return Some(i + 1),
                b'\\' => i += 2,
                _ => i += 1,
            }
        }
    }

    fn value(&mut self) -> Option<()> {
        self.space();
        let (from, kept) = (self.at, self.out.len());
        let kind = self.patterns.iter().find(|(p, _)| path_matches(p, &self.path)).map(|(_, k)| *k);
        match self.text.get(self.at)? {
            b'{' => {
                self.take(b'{')?;
                self.space();
                if self.take(b'}').is_none() {
                    loop {
                        self.space();
                        let end = self.string_end(self.at)?;
                        let name = String::from_utf8_lossy(&self.text[self.at + 1..end - 1]).into_owned();
                        self.out.extend_from_slice(&self.text[self.at..end]);
                        self.at = end;
                        self.space();
                        self.take(b':')?;
                        self.path.push(name);
                        self.value()?;
                        self.path.pop();
                        self.space();
                        if self.take(b',').is_none() {
                            self.take(b'}')?;
                            break;
                        }
                    }
                }
            }
            b'[' => {
                self.take(b'[')?;
                let inside = self.out.len();
                let mut elements = Vec::new();
                self.space();
                if self.take(b']').is_none() {
                    self.path.push("[]".into());
                    loop {
                        let begins = self.out.len();
                        self.value()?;
                        elements.push(self.out[begins..].to_vec());
                        self.space();
                        if self.take(b',').is_none() {
                            self.take(b']')?;
                            break;
                        }
                    }
                    self.path.pop();
                    if kind == Some(Kind::Unordered) {
                        elements.sort();
                        self.out.truncate(inside);
                        self.out.extend_from_slice(&elements.join(&b','));
                        self.out.push(b']');
                    }
                }
            }
            b'"' => {
                let end = self.string_end(self.at)?;
                self.out.extend_from_slice(&self.text[self.at..end]);
                self.at = end;
            }
            _ => {
                let end =
                    self.text[self.at..].iter().position(|b| b",]} \r\n\t".contains(b)).map_or(self.text.len(), |n| self.at + n);
                serde_json::from_slice::<serde_json::Value>(&self.text[self.at..end]).ok()?;
                self.out.extend_from_slice(&self.text[self.at..end]);
                self.at = end;
            }
        }
        if let Some(mark) = kind.and_then(|k| mark_of(k, &self.text[from..self.at], self.since)) {
            self.out.truncate(kept);
            self.out.extend_from_slice(mark.as_bytes());
        }
        Some(())
    }
}

/// The mark a value gets, or nothing when it is not of the kind.
fn mark_of(kind: Kind, value: &[u8], since: Instant) -> Option<String> {
    let text = std::str::from_utf8(value).ok()?;
    match kind {
        Kind::Unordered => None,
        Kind::Number => text.parse::<f64>().is_ok().then(|| "«number»".into()),
        Kind::Millis => (Instant(text.parse::<i64>().ok()?.checked_mul(SECOND / 1000)?) >= since).then(|| "«time in ms»".into()),
        Kind::Text => text.starts_with('"').then(|| "«text»".into()),
        Kind::Sum => text.parse::<f64>().is_ok().then(|| rounded(text)),
        Kind::ShortIds => text.starts_with('"').then(|| without_short_ids(text)),
        Kind::Cursor => text.starts_with('"').then(|| without_cursor_time(text)),
        Kind::Times => text.starts_with('"').then(|| without_times(text, since)),
        Kind::Time => {
            let text = text.strip_prefix('"')?.strip_suffix('"')?;
            // `+` is written as \u002B by the encoder that is careful with HTML: that is a difference, and both forms are known.
            let end = ["Z", "+00:00", "\\u002B00:00"].into_iter().find(|end| text.ends_with(end))?;
            let moment = text.strip_suffix(end)?;
            let digits = moment.split_once('.').map_or(0, |(_, fraction)| fraction.len());
            let long = if digits > 7 { " too long" } else { "" };
            (moment.contains('T') && Instant::parse(moment)? >= since).then(|| format!("«time {end}{long}»"))
        }
    }
}

/// A number of more than twelve digits with the first twelve of them; any other as it was written.
fn rounded(text: &str) -> String {
    let (mantissa, exponent) = text.find(['e', 'E']).map_or((text, ""), |at| text.split_at(at));
    let digits = mantissa.trim_start_matches(['-', '0', '.']).bytes().filter(u8::is_ascii_digit).count();
    if digits <= 12 || !mantissa.contains('.') {
        return text.to_string();
    }
    let value: f64 = mantissa.parse().expect("the whole was a number");
    let whole = value.abs().log10().floor();
    #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "a mantissa of at most seventeen digits")]
    let after = (11.0 - whole).max(0.0) as usize;
    let short = format!("{value:.after$}");
    let needed = format!("{:e}", value.abs()).split('e').next().unwrap_or_default().bytes().filter(u8::is_ascii_digit).count();
    let form = if digits == needed { "" } else { " in another form" };
    format!("{}{exponent}{form}", short.trim_end_matches('0').trim_end_matches('.'))
}

fn without_short_ids(text: &str) -> String {
    let is_id =
        |rest: &str| rest.len() > 8 && rest.as_bytes()[..8].iter().all(|b| b.is_ascii_hexdigit()) && rest.as_bytes()[8] == b']';
    let mut parts = text.split('[');
    let mut out = parts.next().unwrap_or_default().to_string();
    for part in parts {
        out.push('[');
        out.push_str(&if is_id(part) { format!("«id»{}", &part[8..]) } else { part.to_string() });
    }
    out
}

/// A cursor of logs is the time and the id of the last event, when it was asked, the window and a check of the question; one of
/// traces has four parts before the time it was asked at.
fn without_cursor_time(text: &str) -> String {
    const BEGINS: &str = "cursor=";
    let Some((before, rest)) = text.split_once(BEGINS) else { return text.to_string() };
    let end = rest.find(|c: char| !c.is_ascii_alphanumeric() && c != '.').unwrap_or(rest.len());
    let mut parts: Vec<&str> = rest[..end].split('.').collect();
    match parts.len() {
        6 => parts[2] = "«time»",
        8 => parts[4] = "«time»",
        _ => {}
    }
    format!("{before}{BEGINS}{}{}", parts.join("."), &rest[end..])
}

/// The text with a mark in the place of every moment that is not before `since`.
fn without_times(text: &str, since: Instant) -> String {
    let mut out = String::new();
    let mut rest = text;
    while let Some(first) = rest.chars().next() {
        // A digit in the middle of a number begins no moment.
        let fresh = !out.ends_with(|c: char| c.is_ascii_digit());
        if let Some((length, moment)) = (fresh && first.is_ascii_digit()).then(|| moment_at(rest)).flatten()
            && moment >= since.plus(-SECOND)
        {
            out.push_str("«time»");
            rest = &rest[length..];
        } else {
            out.push(first);
            rest = &rest[first.len_utf8()..];
        }
    }
    out
}

/// The moment a text begins with, and its length: `2027-01-02 10:20:30`, or `2 Jan 2027 10:20:30 +0500` as mail and cookies
/// have it, `GMT` in the place of the offset.
fn moment_at(text: &str) -> Option<(usize, Instant)> {
    if let Some(moment) = text.get(..19).and_then(Instant::parse) {
        return Some((19, moment));
    }
    // Of a moment without its seconds the last one is taken: the run may have begun within that minute.
    if let Some(minute) = text.get(..20).and_then(|t| t.strip_suffix(" UTC")) {
        return Some((16, Instant::parse(&format!("{minute}:59"))?));
    }
    let words: Vec<&str> = text.splitn(6, [' ', ';', '"', '\r', '\n']).take(5).collect();
    let [day, month, year, clock, zone] = words[..] else { return None };
    let zone = zone.get(..if zone.starts_with("GMT") { 3 } else { 5 })?;
    let month = 1 + ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"]
        .iter()
        .position(|m| *m == month)?;
    let local = Instant::parse(&format!("{year}-{month:02}-{day:0>2}T{clock}"))?;
    let offset = match zone {
        "GMT" => 0,
        _ => {
            let (sign, hours, minutes) =
                (zone.get(..1)?, zone.get(1..3)?.parse::<i64>().ok()?, zone.get(3..5)?.parse::<i64>().ok()?);
            (hours * HOUR + minutes * MINUTE) * if sign == "-" { -1 } else { 1 }
        }
    };
    Some((words[..4].iter().map(|w| w.len() + 1).sum::<usize>() + zone.len(), local.plus(-offset)))
}

fn path_matches(pattern: &[&str], path: &[String]) -> bool {
    match (pattern.split_first(), path.split_first()) {
        (None, None) => true,
        (Some((&"**", rest)), _) => path_matches(rest, path) || (!path.is_empty() && path_matches(pattern, &path[1..])),
        (Some((first, rest)), Some((name, others))) => (*first == "*" || first == name) && path_matches(rest, others),
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SINCE: Instant = Instant(1_798_848_000_000_000_000); // 2027-01-02

    fn masked(text: &str, pattern: &str, kind: Kind) -> String {
        let pattern = if pattern == "." { Vec::new() } else { pattern.split('.').collect() };
        String::from_utf8(scan(text.as_bytes(), &[(pattern, kind)], SINCE).expect("JSON")).unwrap()
    }

    #[test]
    fn only_the_named_value_is_cut_out_and_the_rest_stays_as_it_was_written() {
        let text = r#"{ "a": 1.50, "b":[{"t":"2027-01-02T10:20:30.1234567+00:00","n":-0.0},{"t":"soon","n":1e20}], "c":"ж\"}" }"#;
        assert_eq!(
            masked(text, "b.*.t", Kind::Time),
            r#"{ "a": 1.50, "b":[{"t":«time +00:00»,"n":-0.0},{"t":"soon","n":1e20}], "c":"ж\"}" }"#
        );
        assert_eq!(masked(text, "**.n", Kind::Number).matches("«number»").count(), 2);
    }

    #[test]
    fn a_value_of_another_kind_is_not_hidden() {
        assert_eq!(masked(r#"{"a":"5"}"#, "a", Kind::Number), r#"{"a":"5"}"#);
        assert_eq!(masked(r#"{"a":null}"#, "a", Kind::Time), r#"{"a":null}"#);
        assert_eq!(masked(r#"{"a":"2027-01-02 10:20:30Z"}"#, "a", Kind::Time), r#"{"a":"2027-01-02 10:20:30Z"}"#);
    }

    #[test]
    fn what_is_no_json_comes_back_as_it_was() {
        let asked = Asked { step: "diagnostics", request: "GET /api/diagnostics", since: SINCE };
        assert_eq!(mask_json(b"{\"a\":", asked), b"{\"a\":");
        assert_eq!(mask_json(b"<html>", asked), b"<html>");
    }

    #[test]
    fn a_moment_before_the_run_is_compared() {
        let text = r#"{"a":"2027-01-01T23:59:59Z","b":"2027-01-02T00:00:00.123Z"}"#;
        assert_eq!(masked(text, "*", Kind::Time), r#"{"a":"2027-01-01T23:59:59Z","b":«time Z»}"#);
        assert_eq!(
            masked("[1798848000000,1798847999999,1798848000000000]", "[]", Kind::Millis),
            "[«time in ms»,1798847999999,1798848000000000]"
        );
        let mail = "Date: 2 Jan 2027 20:37:10 +0500, 2 Jan 2027 04:37:10 +0500, 2027-01-02 15:37:10 UTC, 2026-11-02 15:37:10 12";
        assert_eq!(without_times(mail, SINCE), "Date: «time», 2 Jan 2027 04:37:10 +0500, «time» UTC, 2026-11-02 15:37:10 12");
        assert_eq!(
            without_times("(saved 2027-01-02 00:00 UTC, 2027-01-01 23:58 UTC)", SINCE),
            "(saved «time» UTC, 2027-01-01 23:58 UTC)"
        );
        assert_eq!(without_times("N; expires=Mon, 01 Feb 2027 15:34:43 GMT; path=/", SINCE), "N; expires=Mon, «time»; path=/");
    }

    #[test]
    fn a_short_id_is_cut_out_of_a_text() {
        let text = r#"["Saved [4c8e3845]. Row [1], [4c8e384g], [4c8e38451], ж ["]"#;
        assert_eq!(masked(text, "[]", Kind::ShortIds), r#"["Saved [«id»]. Row [1], [4c8e384g], [4c8e38451], ж ["]"#);
    }

    #[test]
    fn of_a_cursor_only_the_time_is_hidden() {
        for (text, same) in [
            ("more: cursor=4uv8v.30sim.4uv8w.4uv8t.4uv8u.79d88470\\n", "more: cursor=4uv8v.30sim.«time».4uv8t.4uv8u.79d88470\\n"),
            ("cursor=t1.1798.0.73ceb.1798906602865.17988.17989.bada", "cursor=t1.1798.0.73ceb.«time».17988.17989.bada"),
            ("cursor=1798.0", "cursor=1798.0"),
            ("no more", "no more"),
        ] {
            assert_eq!(without_cursor_time(text), same);
        }
    }

    #[test]
    fn of_a_sum_only_the_last_digits_may_differ() {
        for (a, b) in [
            ("0.5533333333333335", "0.5533333333333333"),
            ("1.2000000000000002", "1.2"),
            ("-15.599999999999996", "-15.6"),
            ("1.2345678901234567E-05", "1.2345678901234565E-05"),
            ("2.65504048371264", "2.6550404837126405"),
        ] {
            assert_eq!(rounded(a), rounded(b));
        }
        for (a, b) in [
            ("0.5533333333333335", "0.5533333333433335"),
            ("1.20", "1.2"),
            ("1E20", "1e+20"),
            ("9007199254740993", "9007199254740992"),
            ("0.1", "0.10000000149011612"),
        ] {
            assert_ne!(rounded(a), rounded(b));
        }
    }

    #[test]
    fn a_set_is_compared_in_any_order_and_nothing_gets_lost_in_it() {
        let set = |text: &str| masked(text, ".", Kind::Unordered);
        assert_eq!(set("[3,1,2]"), set("[2,3,1]"));
        assert_ne!(set("[3,1,2]"), set("[2,3]"));
        assert_ne!(set("[3,1,1]"), set("[3,1]"));
        assert_eq!(set("[]"), "[]");
        assert_eq!(masked(r#"{"a":[[2,1],[1,2]]}"#, "a", Kind::Unordered), r#"{"a":[[1,2],[2,1]]}"#);
    }

    #[test]
    fn of_an_address_one_parameter_is_hidden() {
        assert_eq!(without_parameter("https://a/b?x=1&state=abc&y=2", "state"), "https://a/b?x=1&state=«text»&y=2");
    }

    #[test]
    fn a_route_is_matched_by_its_segments() {
        assert!(route_matches("GET /api/users/{id}", "GET /api/users/7?x=/y"));
        assert!(!route_matches("GET /api/users/{id}", "GET /api/users"));
        assert!(!route_matches("GET /api/users/{id}", "PUT /api/users/7"));
        assert!(!route_matches("GET /api/users/{id}", "GET /api/users/7/sessions"));
    }

    #[test]
    fn every_mask_says_why_and_none_covers_a_whole_answer() {
        for mask in MASKS {
            assert!(mask.why.len() > 10, "{} {} has no reason", mask.route, mask.at);
            assert!(!mask.at.is_empty() && mask.at != "**" && mask.at != "*", "{} hides everything", mask.route);
        }
    }
}
