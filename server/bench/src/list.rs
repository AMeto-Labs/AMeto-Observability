//! Everything a server is asked, in the order it is asked.
//!
//! What only reads comes first, over the data of the directory; what changes something after it. A test (`every_endpoint`) reads
//! the routes out of the C# sources and fails when one of them has no request here.

mod admin;
#[cfg(test)]
mod every_endpoint;
mod ingest;
mod logs;
mod mcp;
mod metrics;
mod roles;
mod traces;

use crate::scene::Scene;
use crate::step::Step;
use crate::time::{HOUR, Instant};

/// The window every question about the data gives by name: no answer may depend on the time it is asked at.
#[derive(Clone)]
pub struct Window {
    pub from: String,
    pub to: String,
    /// A quarter of an hour inside it, cut so that both ends fall between two events.
    pub part_from: String,
    pub part_to: String,
    /// The hour that lies in the write-ahead logs alone when the server starts.
    pub last_from: String,
}

impl Window {
    fn of(scene: &Scene) -> Self {
        let at = |offset: i64| scene.start.plus(offset).iso();
        let minute = HOUR / 60;
        Self {
            from: at(0),
            to: at(6 * HOUR + 10 * minute),
            part_from: at(2 * HOUR + 7 * minute + 1),
            part_to: at(2 * HOUR + 22 * minute + 1),
            last_from: at(5 * HOUR),
        }
    }
}

/// The whole list. `now` is the moment the run began: what is sent during it bears times near it, the same for both servers.
/// Without it the steps that send such times are left out, and the pages of the client, and the answers are the same on any day:
/// those can be kept.
pub fn all(scene: &Scene, now: Option<Instant>) -> Vec<Step> {
    let window = Window::of(scene);
    let mut steps = Vec::new();
    steps.extend(logs::reading(&window));
    steps.extend(traces::reading(scene, &window));
    steps.extend(metrics::reading(&window));
    steps.extend(admin::reading());
    steps.extend(mcp::reading(&window));
    steps.extend(admin::settings());
    steps.extend(mcp::settings());
    if let Some(now) = now {
        steps.extend(ingest::sending(now));
        steps.extend(admin::alerts(now));
        steps.extend(admin::pages());
    }
    steps.extend(logs::deleting(&window));
    steps.extend(roles::sweep());
    steps.extend(admin::last());
    steps
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::KEPT_START;
    use crate::step::{What, Who};

    #[test]
    fn every_step_has_a_name_of_its_own() {
        let steps = all(&Scene { start: KEPT_START, scale: 1 }, Some(KEPT_START));
        let mut names: Vec<&str> = steps.iter().map(|s| s.name.as_str()).collect();
        names.sort_unstable();
        let twice: Vec<&&str> = names.windows(2).filter(|w| w[0] == w[1]).map(|w| &w[0]).collect();
        assert!(twice.is_empty(), "two steps are named {twice:?}");
    }

    /// A name nobody set goes as `none`, and the answer is then a refusal both servers agree about.
    #[test]
    fn every_name_in_a_request_was_set_before() {
        let keys = crate::settings::KEYS.iter().map(|(name, ..)| *name);
        let mut known: Vec<String> = ["sink", "sink-mail"].into_iter().chain(keys).map(String::from).collect();
        let mut unknown = Vec::new();
        let scene = Scene { start: KEPT_START, scale: 1 };
        for step in crate::settings::all().into_iter().chain(all(&scene, Some(KEPT_START))) {
            let text = match &step.what {
                What::Http(call) | What::Live { call, .. } | What::Until { call, .. } | What::Repeat { call, .. } => {
                    format!("{}{:?}{}", call.path, call.headers, String::from_utf8_lossy(&call.body))
                }
                _ => String::new(),
            };
            let used = text.split('«').skip(1).filter_map(|rest| rest.split_once('»')).map(|(name, _)| name.to_string());
            let who = match step.who {
                Who::Key(name) | Who::Profile(name) => Some(name.to_string()),
                _ => None,
            };
            unknown.extend(used.chain(who).filter(|name| !known.contains(name)).map(|name| format!("{name} in «{}»", step.name)));
            known.extend(step.captures.iter().map(|c| c.name.to_string()));
        }
        assert!(unknown.is_empty(), "{unknown:#?}");
    }
}
