//! Two servers over copies of the same directories, asked the same.
//!
//! The two go one after the other, on the same port and at the same path, so that neither stands in an answer as a difference.
//! Directories go side by side, each with ports of its own.

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use anyhow::{Context, Result, bail};

use crate::answer::{Answered, compare, load};
use crate::archive;
use crate::list;
use crate::plant::Planter;
use crate::run::{Runner, copy_directory, fresh_directory};
use crate::seed::Directory;
use crate::time::Instant;

/// The answers of v1.1.2 kept beside a directory.
pub const KEPT_ANSWERS: &str = "answers.jsonl.gz";

/// How long a store may take to read its files and to write anew those of an older format.
const SETTLE: Duration = Duration::from_secs(150);

/// Starts `server` over a copy of `directory` and asks it the whole list; without `now`, what gives the same on any day.
pub async fn ask(server: &Path, directory: &Path, work: &Path, port: u16, now: Option<Instant>) -> Result<Vec<Answered>> {
    Ok(run(server, directory, work, port, now, None).await?.0)
}

/// The same, with every answer spoilt on the side: whether the comparison would have seen it.
pub async fn plant(server: &Path, directory: &Path, work: &Path, port: u16) -> Result<Planter> {
    run(server, directory, work, port, Some(Instant::now()), Some(Planter::new())).await?.1.context("it comes back")
}

async fn run(
    server: &Path,
    directory: &Path,
    work: &Path,
    port: u16,
    now: Option<Instant>,
    planter: Option<Planter>,
) -> Result<(Vec<Answered>, Option<Planter>)> {
    let known = Directory::read(directory)?;
    let data = fresh_directory(work)?.join("data");
    let zip = directory.join("data.zip");
    if zip.is_file() {
        archive::unpack(&zip, &data)?;
    } else {
        copy_directory(&directory.join("data"), &data)?;
    }
    let mut runner = Runner::start(server, &data, port, known.vars(), &[], &[]).await?;
    runner.settle(SETTLE).await?;
    runner.planter = planter;
    let mut answers = Vec::new();
    for step in list::all(&known.scene(), now) {
        match runner.ask(&step).await {
            Ok(answer) => answers.push(answer),
            Err(error) => bail!("{error:#}\n{}", runner.server().last_lines(20)),
        }
    }
    let planter = runner.planter.take();
    runner.kill()?;
    Ok((answers, planter))
}

/// Compares over every directory, `jobs` of them at a time; true when nothing differs.
pub async fn all(a: &Path, b: Option<&Path>, directories: &[PathBuf], work: &Path, port: u16, jobs: usize) -> Result<bool> {
    let gate = Arc::new(tokio::sync::Semaphore::new(jobs.max(1)));
    let mut running = tokio::task::JoinSet::new();
    for (i, directory) in directories.iter().enumerate() {
        let (a, b, directory, gate) = (a.to_path_buf(), b.map(Path::to_path_buf), directory.clone(), gate.clone());
        let name = directory.file_name().context("a directory has a name")?.to_string_lossy().into_owned();
        let work = work.join(&name);
        let port = port + u16::try_from(i)? * 10;
        running.spawn(async move {
            let _turn = gate.acquire().await?;
            one(&a, b.as_deref(), &directory, &work, port)
                .await
                .with_context(|| name.clone())
                .map(|(asked, text, same)| (name, asked, text, same))
        });
    }
    let mut same = true;
    while let Some(done) = running.join_next().await {
        match done? {
            Ok((name, asked, text, equal)) => {
                println!("{name}: {asked} requests, {text}");
                same &= equal;
            }
            Err(error) => {
                println!("{error:#}");
                same = false;
            }
        }
    }
    Ok(same)
}

async fn one(a: &Path, b: Option<&Path>, directory: &Path, work: &Path, port: u16) -> Result<(usize, String, bool)> {
    let now = b.map(|_| Instant::now());
    let first = ask(a, directory, work, port, now).await?;
    let second = match b {
        Some(b) => ask(b, directory, work, port, now).await?,
        None => load(&directory.join(KEPT_ANSWERS))?,
    };
    let differences = compare(&first, &second);
    let mut text =
        if differences.is_empty() { "no difference".to_string() } else { format!("{} differences", differences.len()) };
    for difference in &differences {
        text.push_str(&format!("\n  {} ({})\n    {}", difference.step, difference.asks, difference.what.replace('\n', "\n    ")));
    }
    Ok((first.len(), text, differences.is_empty()))
}
