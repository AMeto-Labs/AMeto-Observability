//! Reads the routes, the query parameters and the tools for AI out of the C# sources, and looks for each in the list of requests.

use std::path::{Path, PathBuf};

use super::all;
use crate::mask::route_matches;
use crate::scene::{KEPT_START, Scene};
use crate::step::{Step, What};

fn sources() -> Vec<(PathBuf, String)> {
    fn walk(directory: &Path, out: &mut Vec<(PathBuf, String)>) {
        for entry in std::fs::read_dir(directory).unwrap_or_else(|e| panic!("{}: {e}", directory.display())) {
            let path = entry.unwrap().path();
            let name = path.file_name().unwrap().to_string_lossy().into_owned();
            if path.is_dir() && !matches!(name.as_str(), "bin" | "obj" | "wwwroot") {
                walk(&path, out);
            } else if name.ends_with(".cs") {
                let text = std::fs::read_to_string(&path).unwrap();
                // A commented line maps nothing.
                let code: Vec<&str> = text.lines().filter(|l| !l.trim_start().starts_with("//")).collect();
                out.push((path, code.join("\n")));
            }
        }
    }
    let mut out = Vec::new();
    walk(&Path::new(env!("CARGO_MANIFEST_DIR")).join("../../src"), &mut out);
    out
}

fn steps() -> Vec<Step> {
    all(&Scene { start: KEPT_START, scale: 1 }, Some(KEPT_START))
}

/// The text between the first two quotes, when nothing but space stands before them.
fn quoted(text: &str) -> Option<&str> {
    text.trim_start().strip_prefix('"')?.split('"').next()
}

/// The names of what a handler takes out of the query: its parameters of a plain type that are not in the route.
fn parameters(handler: &str, route: &str) -> Vec<String> {
    const PLAIN: [&str; 7] = ["string", "int", "long", "double", "bool", "DateTime", "DateTimeOffset"];
    let head = handler.split("=>").next().unwrap_or_default().split(';').next().unwrap_or_default();
    head.split(['(', ',', ')'])
        .filter_map(|one| {
            let mut words = one.split('=').next()?.split_whitespace();
            let (kind, name) = (words.next()?, words.next()?);
            (PLAIN.contains(&kind.trim_end_matches('?')) && words.next().is_none()).then(|| name.to_string())
        })
        .filter(|name| !route.contains(&format!("{{{name}}}")))
        .collect()
}

/// Every route a source maps, as `GET /api/events/{id}`, and what its handler takes out of the query.
fn routes(code: &str) -> Vec<(String, Vec<String>)> {
    const GROUP: &str = "app.MapGroup(";
    let groups: Vec<(&str, &str)> = code
        .match_indices(GROUP)
        .map(|(at, _)| {
            let name = code[..at].trim_end().strip_suffix('=').expect("a group has a name").trim_end();
            let name = name.rsplit(|c: char| !c.is_alphanumeric()).next().unwrap();
            (name, quoted(&code[at + GROUP.len()..]).expect("the prefix of a group is a text"))
        })
        .collect();
    let mut out = Vec::new();
    for method in ["Get", "Post", "Put", "Patch", "Delete"] {
        let map = format!(".Map{method}(");
        for (at, _) in code.match_indices(&map) {
            let on = code[..at].rsplit(|c: char| !c.is_alphanumeric()).next().unwrap();
            let Some(route) = quoted(&code[at + map.len()..]) else {
                panic!("a route that is no text: {}", code[at..].lines().next().unwrap());
            };
            let prefix = groups.iter().find(|(name, _)| *name == on).map_or("", |(_, prefix)| prefix);
            let handler = &code[at + map.len()..];
            let handler = &handler[handler.find(route).expect("it was read there") + route.len()..];
            out.push((format!("{} {prefix}{route}", method.to_uppercase()), parameters(handler, route)));
        }
    }
    out
}

#[test]
fn every_route_of_the_server_is_asked() {
    let sources = sources();
    let mut all: Vec<String> = sources.iter().flat_map(|(_, code)| routes(code)).map(|(route, _)| route).collect();
    assert!(all.len() > 130, "the scan found only {} routes", all.len());
    for other in ["MapMcp(", "MapFallback("] {
        assert!(sources.iter().any(|(_, code)| code.contains(other)), "{other} is gone");
    }
    all.extend(["POST /mcp".into(), "GET /settings/users".into()]);
    // What maps a route in a way the scan does not know would be passed over in silence.
    let unknown = ["MapMethods(", "MapControllers(", "MapHub<", "MapGrpcService", "MapHealthChecks("];
    for (path, code) in &sources {
        assert!(!unknown.iter().any(|m| code.contains(m)), "{} maps a route in a way this test cannot read", path.display());
    }

    let asked: Vec<String> = steps().iter().map(|s| s.asks().replacen("gRPC ", "POST ", 1)).collect();
    let literal = |request: &str| all.iter().any(|r| !r.contains('{') && route_matches(r, request));
    let missing: Vec<&String> = all
        .iter()
        // A request for a route of its own is none for one with a name in the same place.
        .filter(|route| !asked.iter().any(|request| route_matches(route, request) && (!route.contains('{') || !literal(request))))
        .collect();
    assert!(missing.is_empty(), "the bench does not ask {missing:#?}\nput a request for each into server/bench/src/list");
}

#[test]
fn every_query_parameter_is_sent() {
    let asked: Vec<String> = steps().iter().map(Step::asks).collect();
    let mut missing = Vec::new();
    for (path, code) in sources() {
        for (route, names) in routes(&code) {
            for name in names {
                let sent = |a: &&String| a.contains(&format!("?{name}=")) || a.contains(&format!("&{name}="));
                if !asked.iter().filter(sent).any(|a| route_matches(&route, a)) {
                    missing.push(format!("{name} of {route}"));
                }
            }
        }
        for (at, found) in code.match_indices("Request.Query[") {
            let name = quoted(&code[at + found.len()..]).expect("a name");
            if !asked.iter().any(|a| a.contains(&format!("?{name}=")) || a.contains(&format!("&{name}="))) {
                missing.push(format!("{name} of {}", path.display()));
            }
        }
    }
    assert!(missing.is_empty(), "{missing:#?}");
}

#[test]
fn every_tool_for_ai_is_called() {
    let (_, code) = sources().into_iter().find(|(path, _)| path.ends_with("BuiltInTools.cs")).expect("BuiltInTools.cs");
    let tools: Vec<&str> = code
        .lines()
        .filter_map(|l| l.trim().strip_prefix("public const string ")?.split_once('=').and_then(|(_, v)| quoted(v)))
        .filter(|name| name.contains('_'))
        .collect();
    assert!(tools.len() >= 17, "the scan found only {tools:?}");
    let calls: Vec<String> = steps()
        .iter()
        .filter_map(|s| match &s.what {
            What::Http(call) if call.path == "/mcp" => Some(String::from_utf8_lossy(&call.body).into_owned()),
            _ => None,
        })
        .collect();
    let missing: Vec<&&str> = tools.iter().filter(|t| !calls.iter().any(|c| c.contains(&format!("\"name\":\"{t}\"")))).collect();
    assert!(missing.is_empty(), "the bench does not call {missing:?}");
}

#[test]
fn routes_are_read_with_the_prefix_of_their_group() {
    let code = r#"
        var ops = app.MapGroup("/api/alerts").RequireAuthorization();
        ops.MapPost("/{id}/ack", x); app.MapGet("/health", y);
        ops.MapGet(
            "", async (string id, Store store, [FromServices] IT? t, string? from = null, int count = 5) => z);"#;
    let found = routes(code);
    let names: Vec<&str> = found.iter().map(|(route, _)| route.as_str()).collect();
    assert_eq!(names, ["GET /health", "GET /api/alerts", "POST /api/alerts/{id}/ack"]);
    assert_eq!(found[1].1, ["id", "from", "count"]);
    assert_eq!(parameters(", (string id, int days) => x", "/a/{id}"), ["days"]);
}
