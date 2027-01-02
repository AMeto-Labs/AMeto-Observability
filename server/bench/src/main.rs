//! The bench of the Ameto server: it sees a server only from outside, by its process, its HTTP and its files, so the same
//! program measures the C# server and the one in Rust. What it does is in `docs/rust/BENCH.md`.

mod answer;
mod archive;
mod assets;
mod compare;
mod http;
mod inspect;
mod list;
mod load;
mod mask;
mod masks;
mod plant;
mod process;
mod rng;
mod run;
mod scene;
mod seed;
mod settings;
mod sink;
mod step;
mod time;
mod wire;

use std::path::PathBuf;
use std::time::Duration;

use anyhow::Result;
use clap::{Parser, Subcommand};

#[derive(Parser)]
#[command(name = "ameto-bench", about = "Compares and measures Ameto servers from outside")]
struct Arguments {
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    /// Makes a data directory with a server: the scene of the bench and its settings.
    Seed {
        /// The server's binary, or the directory of a release.
        #[arg(long)]
        server: PathBuf,
        /// The name of the release, kept in `bench.json`.
        #[arg(long)]
        release: String,
        /// The directory to make.
        #[arg(long)]
        to: PathBuf,
        #[arg(long, default_value_t = 18_850)]
        port: u16,
        /// How many times as much data.
        #[arg(long, default_value_t = 1)]
        scale: usize,
        /// The data ends now, and not on the day all kept directories have.
        #[arg(long)]
        fresh: bool,
        /// Seconds the server goes on over its files before the last part, for its background work: metrics are rolled up every five
        /// minutes.
        #[arg(long, default_value_t = 0)]
        rest: u64,
        /// A setting of this release, as `Name=value` with the name of its environment variable.
        #[arg(long)]
        setting: Vec<String>,
    },
    /// Measures the memory and the speed of two servers under the same load.
    Load {
        #[arg(long)]
        a: PathBuf,
        /// Without it only the noise is measured: A against a copy of itself.
        #[arg(long)]
        b: Option<PathBuf>,
        /// Seconds of load. Less than ten minutes show the speed, but not yet the level the memory comes to.
        #[arg(long, default_value_t = 600)]
        seconds: u64,
        /// Seconds of silence after it, before the memory at rest is read.
        #[arg(long, default_value_t = 60)]
        rest: u64,
        /// The logical processors all the servers share, as `4-7`.
        #[arg(long, default_value = "4-7", value_parser = load::processors)]
        servers_on: std::vec::Vec<usize>,
        /// The logical processors of the bench itself.
        #[arg(long, default_value = "8-11", value_parser = load::processors)]
        bench_on: std::vec::Vec<usize>,
        #[arg(long, default_value = "ameto-bench-work")]
        work: PathBuf,
        /// The first of twelve ports the run uses.
        #[arg(long, default_value_t = 18_850)]
        port: u16,
    },
    /// Packs a directory `seed` made and the answers a server gives over it: what the repository keeps.
    Keep {
        /// The server whose answers are the expected ones.
        #[arg(long)]
        server: PathBuf,
        #[arg(long)]
        directory: PathBuf,
        #[arg(long)]
        to: PathBuf,
        #[arg(long, default_value = "ameto-bench-work")]
        work: PathBuf,
        #[arg(long, default_value_t = 18_850)]
        port: u16,
    },
    /// Starts a server over a copy of a directory, asks it everything and keeps the answers.
    Ask {
        #[arg(long)]
        server: PathBuf,
        /// A directory `seed` made, or a kept one (`data.zip`).
        #[arg(long)]
        directory: PathBuf,
        /// The file of the answers.
        #[arg(long)]
        out: PathBuf,
        /// Sends it things as well, whose times are of this day: such answers are not for keeping.
        #[arg(long)]
        whole: bool,
        #[arg(long, default_value = "ameto-bench-work")]
        work: PathBuf,
        #[arg(long, default_value_t = 18_850)]
        port: u16,
    },
    /// Asks two servers the same over copies of the same directories, and says where their answers differ.
    Compare {
        #[arg(long)]
        a: PathBuf,
        /// The second server; without one the answers kept beside each directory take its place.
        #[arg(long)]
        b: Option<PathBuf>,
        /// Directories `seed` made, or kept ones.
        #[arg(long, required = true, num_args = 1..)]
        directory: Vec<PathBuf>,
        #[arg(long, default_value = "ameto-bench-work")]
        work: PathBuf,
        /// The first port; every directory takes ten.
        #[arg(long, default_value_t = 18_850)]
        port: u16,
        /// How many directories at a time.
        #[arg(long, default_value_t = 4)]
        jobs: usize,
    },
    /// Spoils every answer of a server in four ways (a number written otherwise, an element lost, two in another order, a wrong
    /// status), and says which of these the comparison would not have seen.
    Plant {
        #[arg(long)]
        server: PathBuf,
        #[arg(long)]
        directory: PathBuf,
        #[arg(long, default_value = "ameto-bench-work")]
        work: PathBuf,
        #[arg(long, default_value_t = 18_850)]
        port: u16,
    },
    /// Lists what may differ between two servers, and why.
    Masks,
    /// Writes the segment of a peer the list of requests sends.
    #[command(hide = true)]
    PeerSegment {
        #[arg(long)]
        server: PathBuf,
        #[arg(long)]
        work: PathBuf,
        #[arg(long)]
        to: PathBuf,
    },
    /// Says which version each file of a data directory is of.
    Inspect { directory: PathBuf },
    /// Sends Ctrl+C to a process on a console of its own. The bench calls itself with it.
    #[command(hide = true)]
    CtrlC { id: u32 },
}

fn main() -> Result<()> {
    let arguments = Arguments::parse();
    if let Command::CtrlC { id } = arguments.command {
        #[cfg(windows)]
        return process::send_ctrl_c(id);
        #[cfg(not(windows))]
        anyhow::bail!("{id}: there is no Ctrl+C to send here");
    }
    tokio::runtime::Builder::new_multi_thread().worker_threads(4).enable_all().build()?.block_on(run(arguments.command))
}

async fn run(command: Command) -> Result<()> {
    match command {
        Command::Seed { server, release, to, port, scale, fresh, rest, setting } => {
            let start = if fresh { time::Instant::now().plus(-scene::SPAN - time::HOUR).whole_hour() } else { scene::KEPT_START };
            let settings =
                setting.iter().filter_map(|s| s.split_once('=')).map(|(n, v)| (n.to_string(), v.to_string())).collect();
            let seed = seed::Seed { server, release, to, start, scale, port, rest: Duration::from_secs(rest), settings };
            let made = seed.make().await?;
            for (kind, version, files) in &made.formats {
                println!("{kind:<32} {version:>3}  {files} files");
            }
            println!("{} events, spans and points", made.sent);
            made.refused.iter().for_each(|line| println!("refused  {line}"));
        }
        Command::Load { a, b, seconds, rest, servers_on, bench_on, work, port } => {
            let (time, rest) = (Duration::from_secs(seconds), Duration::from_secs(rest));
            print!("{}", load::Load { a, b, work, port, time, rest, servers_on, bench_on }.run().await?);
        }
        Command::Keep { server, directory, to, work, port } => {
            std::fs::create_dir_all(&to)?;
            archive::pack(&directory.join("data"), &to.join("data.zip"))?;
            std::fs::copy(directory.join("bench.json"), to.join("bench.json"))?;
            let answers = compare::ask(&server, &to, &work, port, None).await?;
            answer::save(&to.join(compare::KEPT_ANSWERS), &answers)?;
            println!("{} answers and {} bytes of data in {}", answers.len(), to.join("data.zip").metadata()?.len(), to.display());
        }
        Command::Inspect { directory } => {
            for ((kind, version), (files, bytes)) in inspect::versions(&directory)? {
                println!("{kind:<32} {version:>3}  {files:>4} files {bytes:>12} bytes");
            }
        }
        Command::Ask { server, directory, out, whole, work, port } => {
            let now = whole.then(time::Instant::now);
            let answers = compare::ask(&server, &directory, &work, port, now).await?;
            answer::save(&out, &answers)?;
            println!("{} answers in {}", answers.len(), out.display());
        }
        Command::Compare { a, b, directory, work, port, jobs } => {
            if !compare::all(&a, b.as_deref(), &directory, &work, port, jobs).await? {
                std::process::exit(1);
            }
        }
        Command::Plant { server, directory, work, port } => {
            let planter = compare::plant(&server, &directory, &work, port).await?;
            for (way, planted) in plant::WAYS.iter().zip(planter.planted) {
                let missed: Vec<_> = planter.missed.iter().filter(|(w, ..)| w == way).collect();
                println!("{way:?}: {planted} planted, {} not seen", missed.len());
                missed.iter().for_each(|(_, step, place)| println!("  {step}: {place}"));
            }
        }
        Command::Masks => {
            mask::HEADERS.iter().for_each(|(name, why)| println!("every answer | header:{name} | never compared | {why}"));
            masks::MASKS.iter().for_each(|m| println!("{} | {} | {:?} | {}", m.route, m.at, m.kind, m.why));
        }
        Command::PeerSegment { server, work, to } => seed::peer_segment(&server, &work, &to, 18_870).await?,
        Command::CtrlC { .. } => unreachable!("taken care of in main"),
    }
    Ok(())
}
