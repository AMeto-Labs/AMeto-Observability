//! Does the comparison see a difference? Each answer of a run is spoilt on purpose, before anything is masked, in the four ways
//! a server written anew goes wrong, and compared with itself as it was. What is not noticed is a place the masks leave open.

use std::ops::Range;

use crate::answer::{Answered, compare};
use crate::http::Answer;
use crate::rng::Rng;

/// How many places of an answer are spoilt in each way.
const PLACES: usize = 6;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Spoilt {
    /// The same number written another way: `200.0` for `200`, `1.50` for `1.5`.
    Number,
    /// An element of a list, or a frame of a stream, is not there.
    Lost,
    /// Two elements that stand beside each other have changed places.
    Order,
    Status,
}

pub const WAYS: [Spoilt; 4] = [Spoilt::Number, Spoilt::Lost, Spoilt::Order, Spoilt::Status];

/// What came of spoiling a whole run: how often in each way, and where nobody noticed.
pub struct Planter {
    rng: Rng,
    pub planted: [usize; 4],
    pub missed: Vec<(Spoilt, String, String)>,
}

impl Planter {
    pub fn new() -> Self {
        Self { rng: Rng::new(0x9_1a17), planted: [0; 4], missed: Vec::new() }
    }

    /// Spoils `answer` in every way it can be, and looks at each with the eyes of the comparison: `seen` makes of an answer what
    /// is compared.
    pub fn plant(&mut self, answer: &Answer, whole: &Answered, seen: impl Fn(&Answer) -> Answered) {
        for (way, planted) in WAYS.into_iter().zip(0..) {
            for (spoilt, place) in spoil(answer, way, &mut self.rng) {
                self.planted[planted] += 1;
                if compare(std::slice::from_ref(whole), &[seen(&spoilt)]).is_empty() {
                    self.missed.push((way, whole.name.clone(), place));
                }
            }
        }
    }
}

/// Up to `PLACES` spoilt copies of an answer, each with the place where it was spoilt.
pub fn spoil(answer: &Answer, way: Spoilt, rng: &mut Rng) -> Vec<(Answer, String)> {
    if way == Spoilt::Status {
        let status = match answer.status {
            200 => 204,
            401 => 403,
            400 => 422,
            _ => 200,
        };
        return vec![(Answer { status, ..answer.clone() }, format!("{} for {}", status, answer.status))];
    }
    let found = Found::of(&answer.body);
    let count = if way == Spoilt::Number { found.numbers.len() } else { found.pairs(way).len() };
    let mut places: Vec<usize> = (0..count).collect();
    while places.len() > PLACES {
        places.swap_remove(rng.below(places.len() as u64) as usize);
    }
    places
        .into_iter()
        .map(|place| {
            let (body, near) = if way == Spoilt::Number {
                let at = found.numbers[place].clone();
                let written = String::from_utf8_lossy(&answer.body[at.clone()]).into_owned();
                (replaced(&answer.body, at.clone(), written_otherwise(&written).as_bytes()), at)
            } else {
                let (one, next) = found.pairs(way)[place].clone();
                let (first, second) = (&answer.body[one.clone()], &answer.body[next.clone()]);
                let between = &answer.body[one.end..next.start];
                let with = if way == Spoilt::Lost { second.to_vec() } else { [second, between, first].concat() };
                (replaced(&answer.body, one.start..next.end, &with), one)
            };
            (Answer { body, ..answer.clone() }, around(&answer.body, &near))
        })
        .collect()
}

fn written_otherwise(number: &str) -> String {
    match number.find(['e', 'E']) {
        Some(at) => format!("{}.0{}", &number[..at], &number[at..]).replace(".0.0", ".00"),
        None if number.contains('.') => format!("{number}0"),
        None => format!("{number}.0"),
    }
}

fn replaced(text: &[u8], at: Range<usize>, with: &[u8]) -> Vec<u8> {
    [&text[..at.start], with, &text[at.end..]].concat()
}

/// A place in words: what stands before it, and its first characters.
fn around(text: &[u8], at: &Range<usize>) -> String {
    let (from, to) = (at.start.saturating_sub(30), (at.start + 30).min(at.end));
    String::from_utf8_lossy(&text[from..to]).replace('\n', "⏎")
}

/// Where the numbers and the elements of lists stand in a body: one JSON document, or the frames of a stream.
#[derive(Default)]
struct Found {
    numbers: Vec<Range<usize>>,
    lists: Vec<Vec<Range<usize>>>,
    unequal: Vec<(Range<usize>, Range<usize>)>,
    any: Vec<(Range<usize>, Range<usize>)>,
}

impl Found {
    fn of(text: &[u8]) -> Self {
        let mut found = Self::default();
        if text.starts_with(b"data: ") || text.starts_with(b"event: ") || text.starts_with(b"id: ") {
            let (mut frames, mut at) = (Vec::new(), 0);
            for frame in text.split_inclusive(|&b| b == b'\n') {
                if let Some(data) = frame.strip_prefix(b"data: ") {
                    let begins = at + 6;
                    found.value(text, begins);
                    frames.push(begins..begins + data.trim_ascii_end().len());
                }
                at += frame.len();
            }
            found.lists.push(frames);
        } else if serde_json::from_slice::<serde_json::Value>(text).is_ok() {
            found.value(text, 0);
        }
        for list in &found.lists {
            for (one, next) in list.iter().zip(list.iter().skip(1)) {
                found.any.push((one.clone(), next.clone()));
                if text[one.clone()] != text[next.clone()] {
                    found.unequal.push((one.clone(), next.clone()));
                }
            }
        }
        found
    }

    fn pairs(&self, way: Spoilt) -> &[(Range<usize>, Range<usize>)] {
        if way == Spoilt::Order { &self.unequal } else { &self.any }
    }

    /// Walks one value of a text that is known to be JSON, and returns where it ends.
    fn value(&mut self, text: &[u8], from: usize) -> usize {
        let space = |mut at: usize| {
            while text.get(at).is_some_and(u8::is_ascii_whitespace) {
                at += 1;
            }
            at
        };
        let string = |mut at: usize| {
            at += 1;
            while text.get(at).is_some_and(|&b| b != b'"') {
                at += if text[at] == b'\\' { 2 } else { 1 };
            }
            at + 1
        };
        let mut at = space(from);
        match text.get(at) {
            Some(b'"') => string(at),
            Some(open @ (b'{' | b'[')) => {
                let (list, mut elements) = (*open == b'[', Vec::new());
                at = space(at + 1);
                while text.get(at).is_some_and(|b| !b"]}".contains(b)) {
                    if !list {
                        at = space(string(at)) + 1;
                    }
                    at = space(at);
                    let end = self.value(text, at);
                    elements.push(at..end);
                    at = space(end);
                    if text.get(at) == Some(&b',') {
                        at = space(at + 1);
                    }
                }
                if list {
                    self.lists.push(elements);
                }
                at + 1
            }
            Some(first) => {
                let end = text[at..].iter().position(|b| b",]} \r\n\t".contains(b)).map_or(text.len(), |n| at + n);
                if first.is_ascii_digit() || *first == b'-' {
                    self.numbers.push(at..end);
                }
                end
            }
            None => at,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::step::Vars;
    use crate::time::Instant;

    fn answer(kind: &str, body: &str) -> Answer {
        Answer { status: 200, headers: vec![("content-type".into(), kind.into())], body: body.into() }
    }

    fn texts(of: &Answer, way: Spoilt) -> Vec<String> {
        spoil(of, way, &mut Rng::new(1)).into_iter().map(|(a, _)| a.text()).collect()
    }

    #[test]
    fn an_answer_is_spoilt_in_each_way() {
        let one = answer("application/json", r#"{"n":1.5,"of":[{"id":7},{"id":8}],"text":"[1, 2]"}"#);
        assert_eq!(
            texts(&one, Spoilt::Number),
            [
                r#"{"n":1.50,"of":[{"id":7},{"id":8}],"text":"[1, 2]"}"#,
                r#"{"n":1.5,"of":[{"id":7.0},{"id":8}],"text":"[1, 2]"}"#,
                r#"{"n":1.5,"of":[{"id":7},{"id":8.0}],"text":"[1, 2]"}"#,
            ]
        );
        assert_eq!(texts(&one, Spoilt::Lost), [r#"{"n":1.5,"of":[{"id":8}],"text":"[1, 2]"}"#]);
        assert_eq!(texts(&one, Spoilt::Order), [r#"{"n":1.5,"of":[{"id":8},{"id":7}],"text":"[1, 2]"}"#]);
        assert_eq!(spoil(&one, Spoilt::Status, &mut Rng::new(1))[0].0.status, 204);
        assert_eq!(texts(&answer("application/json", "[1E+20,-0]"), Spoilt::Number), ["[1.0E+20,-0]", "[1E+20,-0.0]"]);
        assert!(texts(&answer("application/json", "[1,1]"), Spoilt::Order).is_empty(), "equal ones have no order");
    }

    #[test]
    fn a_frame_of_a_stream_is_lost_as_well() {
        let one = answer("text/event-stream", "data: {\"a\":1}\n\ndata: {\"a\":2}\n\n");
        assert_eq!(texts(&one, Spoilt::Order), ["data: {\"a\":2}\n\ndata: {\"a\":1}\n\n"]);
        assert_eq!(texts(&one, Spoilt::Lost), ["data: {\"a\":2}\n\n"]);
    }

    #[test]
    fn what_is_spoilt_is_seen_and_what_is_masked_is_not() {
        let see = |asks: &'static str| move |a: &Answer| Answered::new("x", asks, a, &Vars::default(), Instant(0));
        let body = r#"{"diskFreeBytes":5,"events":[1,2]}"#;

        let (mut planter, one, seen) = (Planter::new(), answer("application/json", body), see("GET /api/events"));
        planter.plant(&one, &seen(&one), seen);
        assert_eq!(planter.planted, [3, 1, 1, 1]);
        assert_eq!(planter.missed, []);

        let (mut planter, seen) = (Planter::new(), see("GET /api/diagnostics"));
        planter.plant(&one, &seen(&one), seen);
        assert_eq!(planter.missed.len(), 1, "what is free on the disk may be any number: {:?}", planter.missed);
    }
}
