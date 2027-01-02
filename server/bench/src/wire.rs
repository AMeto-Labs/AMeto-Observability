//! The two binary encodings telemetry comes in: MessagePack, and the protobuf of OTLP.
//!
//! OTLP is built once, as its JSON form, and the protobuf is made of that by the table of fields below. So the same batch can be
//! sent both ways, and a difference between the two is the server's.

use base64::Engine;
use serde_json::Value;

// ── MessagePack ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// A value of an event. More than JSON has: MessagePack keeps bytes, 32-bit floats, and maps whose keys are no texts.
#[derive(Clone, Debug)]
pub enum Val {
    Nil,
    Bool(bool),
    Int(i64),
    UInt(u64),
    F32(f32),
    F64(f64),
    Str(String),
    Bin(Vec<u8>),
    Arr(Vec<Val>),
    Map(Vec<(Val, Val)>),
    /// The timestamp extension, in seconds.
    Time(u32),
}

impl From<&str> for Val {
    fn from(text: &str) -> Self {
        Self::Str(text.to_string())
    }
}
impl From<String> for Val {
    fn from(text: String) -> Self {
        Self::Str(text)
    }
}
impl From<i64> for Val {
    fn from(n: i64) -> Self {
        Self::Int(n)
    }
}
impl From<f64> for Val {
    fn from(n: f64) -> Self {
        Self::F64(n)
    }
}
impl From<bool> for Val {
    fn from(b: bool) -> Self {
        Self::Bool(b)
    }
}

/// A map with texts for keys.
pub fn map<const N: usize>(pairs: [(&str, Val); N]) -> Val {
    Val::Map(pairs.into_iter().map(|(k, v)| (Val::from(k), v)).collect())
}

pub fn msgpack(out: &mut Vec<u8>, value: &Val) {
    match value {
        Val::Nil => out.push(0xc0),
        Val::Bool(b) => out.push(0xc2 + u8::from(*b)),
        Val::UInt(n) => unsigned(out, *n),
        Val::Int(n) if *n >= 0 => unsigned(out, *n as u64),
        Val::Int(n) if *n >= -32 => out.push(*n as i8 as u8),
        Val::Int(n) => {
            if let Ok(n) = i8::try_from(*n) {
                out.extend([0xd0, n as u8]);
            } else if let Ok(n) = i16::try_from(*n) {
                out.push(0xd1);
                out.extend(n.to_be_bytes());
            } else if let Ok(n) = i32::try_from(*n) {
                out.push(0xd2);
                out.extend(n.to_be_bytes());
            } else {
                out.push(0xd3);
                out.extend(n.to_be_bytes());
            }
        }
        Val::F32(n) => {
            out.push(0xca);
            out.extend(n.to_be_bytes());
        }
        Val::F64(n) => {
            out.push(0xcb);
            out.extend(n.to_be_bytes());
        }
        Val::Str(text) => {
            sized(out, text.len(), 0xa0, 32, Some(0xd9), 0xda);
            out.extend(text.as_bytes());
        }
        Val::Bin(bytes) => {
            sized(out, bytes.len(), 0, 0, Some(0xc4), 0xc5);
            out.extend(bytes);
        }
        Val::Arr(items) => {
            array_header(out, items.len());
            for item in items {
                msgpack(out, item);
            }
        }
        Val::Map(pairs) => {
            sized(out, pairs.len(), 0x80, 16, None, 0xde);
            for (key, value) in pairs {
                msgpack(out, key);
                msgpack(out, value);
            }
        }
        Val::Time(seconds) => {
            out.extend([0xd6, 0xff]);
            out.extend(seconds.to_be_bytes());
        }
    }
}

pub fn array_header(out: &mut Vec<u8>, len: usize) {
    sized(out, len, 0x90, 16, None, 0xdc);
}

/// A length in its shortest form: in the first byte below `small`, else in one byte (where the type has such a form), two, four.
fn sized(out: &mut Vec<u8>, len: usize, fix: u8, small: usize, one: Option<u8>, two: u8) {
    if len < small {
        out.push(fix | len as u8);
    } else if let (Some(one), Ok(len)) = (one, u8::try_from(len)) {
        out.extend([one, len]);
    } else if let Ok(len) = u16::try_from(len) {
        out.push(two);
        out.extend(len.to_be_bytes());
    } else {
        out.push(two + 1);
        out.extend(u32::try_from(len).expect("less than 4 GB").to_be_bytes());
    }
}

fn unsigned(out: &mut Vec<u8>, n: u64) {
    if n < 128 {
        out.push(n as u8);
    } else if let Ok(n) = u8::try_from(n) {
        out.extend([0xcc, n]);
    } else if let Ok(n) = u16::try_from(n) {
        out.push(0xcd);
        out.extend(n.to_be_bytes());
    } else if let Ok(n) = u32::try_from(n) {
        out.push(0xce);
        out.extend(n.to_be_bytes());
    } else {
        out.push(0xcf);
        out.extend(n.to_be_bytes());
    }
}

// ── Protobuf ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

pub fn varint(out: &mut Vec<u8>, mut n: u64) {
    while n >= 128 {
        out.push(n as u8 | 128);
        n >>= 7;
    }
    out.push(n as u8);
}

pub fn tag(out: &mut Vec<u8>, field: u32, wire: u32) {
    varint(out, u64::from(field << 3 | wire));
}

pub fn bytes_field(out: &mut Vec<u8>, field: u32, bytes: &[u8]) {
    tag(out, field, 2);
    varint(out, bytes.len() as u64);
    out.extend_from_slice(bytes);
}

pub fn fixed64_field(out: &mut Vec<u8>, field: u32, n: u64) {
    tag(out, field, 1);
    out.extend_from_slice(&n.to_le_bytes());
}

pub fn double_field(out: &mut Vec<u8>, field: u32, n: f64) {
    fixed64_field(out, field, n.to_bits());
}

pub fn varint_field(out: &mut Vec<u8>, field: u32, n: u64) {
    tag(out, field, 0);
    varint(out, n);
}

/// How a field of OTLP/JSON is written in protobuf.
#[derive(Clone, Copy)]
enum Kind {
    Text,
    /// An id: hexadecimal in the JSON of OTLP, and not base64 as other bytes.
    Hex,
    Base64,
    Bool,
    Int64,
    SInt32,
    Fixed32,
    Fixed64,
    SFixed64,
    Double,
    PackedFixed64,
    PackedDouble,
    PackedVarint,
    Message(&'static [Field]),
}

struct Field(&'static str, u32, Kind);

use Kind::{
    Base64, Bool, Double, Fixed32, Fixed64, Hex, Int64, Message, PackedDouble, PackedFixed64, PackedVarint, SFixed64, SInt32,
    Text,
};

static ANY: [Field; 7] = [
    Field("stringValue", 1, Text),
    Field("boolValue", 2, Bool),
    Field("intValue", 3, Int64),
    Field("doubleValue", 4, Double),
    Field("arrayValue", 5, Message(&ARRAY)),
    Field("kvlistValue", 6, Message(&LIST)),
    Field("bytesValue", 7, Base64),
];
static ARRAY: [Field; 1] = [Field("values", 1, Message(&ANY))];
static LIST: [Field; 1] = [Field("values", 1, Message(&PAIR))];
static PAIR: [Field; 2] = [Field("key", 1, Text), Field("value", 2, Message(&ANY))];
static RESOURCE: [Field; 1] = [Field("attributes", 1, Message(&PAIR))];
static SCOPE: [Field; 3] = [Field("name", 1, Text), Field("version", 2, Text), Field("attributes", 3, Message(&PAIR))];

static LOG_RECORD: [Field; 9] = [
    Field("timeUnixNano", 1, Fixed64),
    Field("severityNumber", 2, Int64),
    Field("severityText", 3, Text),
    Field("body", 5, Message(&ANY)),
    Field("attributes", 6, Message(&PAIR)),
    Field("flags", 8, Fixed32),
    Field("traceId", 9, Hex),
    Field("spanId", 10, Hex),
    Field("observedTimeUnixNano", 11, Fixed64),
];
static SCOPE_LOGS: [Field; 2] = [Field("scope", 1, Message(&SCOPE)), Field("logRecords", 2, Message(&LOG_RECORD))];
static RESOURCE_LOGS: [Field; 2] = [Field("resource", 1, Message(&RESOURCE)), Field("scopeLogs", 2, Message(&SCOPE_LOGS))];
static LOGS: [Field; 1] = [Field("resourceLogs", 1, Message(&RESOURCE_LOGS))];

static STATUS: [Field; 2] = [Field("message", 2, Text), Field("code", 3, Int64)];
static EVENT: [Field; 4] = [
    Field("timeUnixNano", 1, Fixed64),
    Field("name", 2, Text),
    Field("attributes", 3, Message(&PAIR)),
    Field("droppedAttributesCount", 4, Int64),
];
static LINK: [Field; 4] =
    [Field("traceId", 1, Hex), Field("spanId", 2, Hex), Field("traceState", 3, Text), Field("attributes", 4, Message(&PAIR))];
static SPAN: [Field; 12] = [
    Field("traceId", 1, Hex),
    Field("spanId", 2, Hex),
    Field("traceState", 3, Text),
    Field("parentSpanId", 4, Hex),
    Field("name", 5, Text),
    Field("kind", 6, Int64),
    Field("startTimeUnixNano", 7, Fixed64),
    Field("endTimeUnixNano", 8, Fixed64),
    Field("attributes", 9, Message(&PAIR)),
    Field("events", 11, Message(&EVENT)),
    Field("links", 13, Message(&LINK)),
    Field("status", 15, Message(&STATUS)),
];
static SCOPE_SPANS: [Field; 2] = [Field("scope", 1, Message(&SCOPE)), Field("spans", 2, Message(&SPAN))];
static RESOURCE_SPANS: [Field; 2] = [Field("resource", 1, Message(&RESOURCE)), Field("scopeSpans", 2, Message(&SCOPE_SPANS))];
static TRACES: [Field; 1] = [Field("resourceSpans", 1, Message(&RESOURCE_SPANS))];

static EXEMPLAR: [Field; 6] = [
    Field("timeUnixNano", 2, Fixed64),
    Field("asDouble", 3, Double),
    Field("spanId", 4, Hex),
    Field("traceId", 5, Hex),
    Field("asInt", 6, SFixed64),
    Field("filteredAttributes", 7, Message(&PAIR)),
];
static NUMBER: [Field; 6] = [
    Field("startTimeUnixNano", 2, Fixed64),
    Field("timeUnixNano", 3, Fixed64),
    Field("asDouble", 4, Double),
    Field("exemplars", 5, Message(&EXEMPLAR)),
    Field("asInt", 6, SFixed64),
    Field("attributes", 7, Message(&PAIR)),
];
static HISTOGRAM_POINT: [Field; 10] = [
    Field("startTimeUnixNano", 2, Fixed64),
    Field("timeUnixNano", 3, Fixed64),
    Field("count", 4, Fixed64),
    Field("sum", 5, Double),
    Field("bucketCounts", 6, PackedFixed64),
    Field("explicitBounds", 7, PackedDouble),
    Field("exemplars", 8, Message(&EXEMPLAR)),
    Field("attributes", 9, Message(&PAIR)),
    Field("min", 11, Double),
    Field("max", 12, Double),
];
static BUCKETS: [Field; 2] = [Field("offset", 1, SInt32), Field("bucketCounts", 2, PackedVarint)];
static EXPONENTIAL_POINT: [Field; 8] = [
    Field("attributes", 1, Message(&PAIR)),
    Field("startTimeUnixNano", 2, Fixed64),
    Field("timeUnixNano", 3, Fixed64),
    Field("count", 4, Fixed64),
    Field("sum", 5, Double),
    Field("scale", 6, SInt32),
    Field("zeroCount", 7, Fixed64),
    Field("positive", 8, Message(&BUCKETS)),
];
static QUANTILE: [Field; 2] = [Field("quantile", 1, Double), Field("value", 2, Double)];
static SUMMARY_POINT: [Field; 6] = [
    Field("startTimeUnixNano", 2, Fixed64),
    Field("timeUnixNano", 3, Fixed64),
    Field("count", 4, Fixed64),
    Field("sum", 5, Double),
    Field("quantileValues", 6, Message(&QUANTILE)),
    Field("attributes", 7, Message(&PAIR)),
];
static GAUGE: [Field; 1] = [Field("dataPoints", 1, Message(&NUMBER))];
static SUM: [Field; 3] =
    [Field("dataPoints", 1, Message(&NUMBER)), Field("aggregationTemporality", 2, Int64), Field("isMonotonic", 3, Bool)];
static HISTOGRAM: [Field; 2] = [Field("dataPoints", 1, Message(&HISTOGRAM_POINT)), Field("aggregationTemporality", 2, Int64)];
static EXPONENTIAL: [Field; 2] = [Field("dataPoints", 1, Message(&EXPONENTIAL_POINT)), Field("aggregationTemporality", 2, Int64)];
static SUMMARY: [Field; 1] = [Field("dataPoints", 1, Message(&SUMMARY_POINT))];
static METRIC: [Field; 8] = [
    Field("name", 1, Text),
    Field("description", 2, Text),
    Field("unit", 3, Text),
    Field("gauge", 5, Message(&GAUGE)),
    Field("sum", 7, Message(&SUM)),
    Field("histogram", 9, Message(&HISTOGRAM)),
    Field("exponentialHistogram", 10, Message(&EXPONENTIAL)),
    Field("summary", 11, Message(&SUMMARY)),
];
static SCOPE_METRICS: [Field; 2] = [Field("scope", 1, Message(&SCOPE)), Field("metrics", 2, Message(&METRIC))];
static RESOURCE_METRICS: [Field; 2] =
    [Field("resource", 1, Message(&RESOURCE)), Field("scopeMetrics", 2, Message(&SCOPE_METRICS))];
static METRICS: [Field; 1] = [Field("resourceMetrics", 1, Message(&RESOURCE_METRICS))];

/// An `Export…ServiceRequest` in JSON as the same request in protobuf. A field the table does not know stops the bench: it would
/// be in one of the two forms only.
pub fn otlp_protobuf(request: &Value) -> Vec<u8> {
    let fields: &'static [Field] = match request.as_object().and_then(|o| o.keys().next()).map(String::as_str) {
        Some("resourceLogs") => &LOGS,
        Some("resourceSpans") => &TRACES,
        Some("resourceMetrics") => &METRICS,
        other => panic!("{other:?} is no OTLP request"),
    };
    let mut out = Vec::new();
    message(&mut out, request, fields);
    out
}

fn message(out: &mut Vec<u8>, value: &Value, fields: &'static [Field]) {
    let object = value.as_object().unwrap_or_else(|| panic!("{value} is no message"));
    for (name, value) in object {
        let Field(_, number, kind) =
            fields.iter().find(|f| f.0 == name).unwrap_or_else(|| panic!("no field {name} in the table"));
        match (value, kind) {
            (Value::Array(items), PackedFixed64 | PackedDouble | PackedVarint) => {
                let mut packed = Vec::new();
                for item in items {
                    match kind {
                        PackedFixed64 => packed.extend(whole(item).to_le_bytes()),
                        PackedDouble => packed.extend(real(item).to_le_bytes()),
                        _ => varint(&mut packed, whole(item) as u64),
                    }
                }
                bytes_field(out, *number, &packed);
            }
            (Value::Array(items), _) => items.iter().for_each(|item| one(out, *number, *kind, item)),
            _ => one(out, *number, *kind, value),
        }
    }
}

fn one(out: &mut Vec<u8>, number: u32, kind: Kind, value: &Value) {
    match kind {
        Text => bytes_field(out, number, text(value).as_bytes()),
        Hex => bytes_field(out, number, &unhex(text(value))),
        Base64 => {
            let bytes = base64::engine::general_purpose::STANDARD.decode(text(value)).expect("base64");
            bytes_field(out, number, &bytes);
        }
        Bool => varint_field(out, number, u64::from(value.as_bool().expect("a bool"))),
        Int64 => varint_field(out, number, whole(value) as u64),
        SInt32 => {
            let n = whole(value);
            varint_field(out, number, ((n << 1) ^ (n >> 63)) as u64);
        }
        Fixed32 => {
            tag(out, number, 5);
            out.extend((whole(value) as u32).to_le_bytes());
        }
        Fixed64 | SFixed64 => fixed64_field(out, number, whole(value) as u64),
        Double => double_field(out, number, real(value)),
        Message(fields) => {
            let mut inner = Vec::new();
            message(&mut inner, value, fields);
            bytes_field(out, number, &inner);
        }
        PackedFixed64 | PackedDouble | PackedVarint => panic!("a packed field is an array"),
    }
}

fn text(value: &Value) -> &str {
    value.as_str().unwrap_or_else(|| panic!("{value} is no text"))
}

/// A whole number of OTLP/JSON: 64-bit ones are written as texts.
fn whole(value: &Value) -> i64 {
    match value {
        Value::String(text) => text.parse().unwrap_or_else(|_| text.parse::<u64>().expect("a whole number") as i64),
        _ => value.as_i64().unwrap_or_else(|| panic!("{value} is no whole number")),
    }
}

fn real(value: &Value) -> f64 {
    match value {
        Value::String(text) => match text.as_str() {
            "NaN" => f64::NAN,
            "Infinity" => f64::INFINITY,
            "-Infinity" => f64::NEG_INFINITY,
            _ => text.parse().expect("a number"),
        },
        _ => value.as_f64().unwrap_or_else(|| panic!("{value} is no number")),
    }
}

pub fn hex(bytes: &[u8]) -> String {
    use std::fmt::Write;
    bytes.iter().fold(String::new(), |mut out, b| {
        write!(out, "{b:02x}").expect("a String takes everything");
        out
    })
}

pub fn unhex(text: &str) -> Vec<u8> {
    text.as_bytes()
        .chunks(2)
        .map(|pair| u8::from_str_radix(std::str::from_utf8(pair).expect("ASCII"), 16).expect("hexadecimal"))
        .collect()
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    fn packed(value: &Val) -> Vec<u8> {
        let mut out = Vec::new();
        msgpack(&mut out, value);
        out
    }

    #[test]
    fn whole_numbers_take_their_shortest_form() {
        assert_eq!(packed(&Val::Int(5)), [5]);
        assert_eq!(packed(&Val::Int(-1)), [0xff]);
        assert_eq!(packed(&Val::Int(-33)), [0xd0, 0xdf]);
        assert_eq!(packed(&Val::Int(200)), [0xcc, 200]);
        assert_eq!(packed(&Val::Int(-40_000)), [0xd2, 0xff, 0xff, 0x63, 0xc0]);
        assert_eq!(packed(&Val::UInt(u64::MAX)), [0xcf, 255, 255, 255, 255, 255, 255, 255, 255]);
    }

    #[test]
    fn texts_and_lists_take_their_shortest_form() {
        assert_eq!(packed(&"ab".into()), [0xa2, b'a', b'b']);
        assert_eq!(packed(&"x".repeat(40).into())[..2], [0xd9, 40]);
        assert_eq!(packed(&"x".repeat(300).into())[..3], [0xda, 1, 44]);
        assert_eq!(packed(&Val::Bin(vec![1])), [0xc4, 1, 1]);
        assert_eq!(packed(&map([("a", Val::Nil)])), [0x81, 0xa1, b'a', 0xc0]);
        assert_eq!(packed(&Val::Arr(vec![Val::Nil; 16]))[..3], [0xdc, 0, 16]);
    }

    #[test]
    fn a_log_record_in_protobuf() {
        let request = json!({ "resourceLogs": [ { "scopeLogs": [ { "logRecords": [
            { "timeUnixNano": "1", "severityNumber": 9, "body": { "stringValue": "hi" }, "spanId": "00000000000000ff" }
        ] } ] } ] });
        let record = [9, 1, 0, 0, 0, 0, 0, 0, 0, 16, 9, 42, 4, 10, 2, b'h', b'i', 82, 8, 0, 0, 0, 0, 0, 0, 0, 255];
        let mut expected = vec![10, record.len() as u8 + 4, 18, record.len() as u8 + 2, 18, record.len() as u8];
        expected.extend(record);
        assert_eq!(otlp_protobuf(&request), expected);
    }

    #[test]
    #[should_panic(expected = "no field")]
    fn a_field_the_table_lacks_is_not_passed_over() {
        otlp_protobuf(&json!({ "resourceLogs": [ { "schemaUrl": "x" } ] }));
    }
}
