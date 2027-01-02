//! A server process: started over a data directory, watched from outside, stopped with the bench.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, bail};

use crate::http::{Call, Client};

/// The time a server has to answer its first request. Windows Defender reads a new binary of 120 MB before it runs.
const START: Duration = Duration::from_secs(120);
/// The time a server has to end by itself once it is asked to.
const STOP: Duration = Duration::from_secs(40);

/// How a server is started.
#[derive(Clone, Debug)]
pub struct Launch {
    /// The server's binary, or the directory it lies in.
    pub server: PathBuf,
    pub data: PathBuf,
    pub port: u16,
    /// The port of OTLP over gRPC; 0 leaves it off. Releases before v1.0.7.49 do not have one.
    pub grpc_port: u16,
    /// Settings as environment variables, over the bench's own.
    pub settings: Vec<(String, String)>,
    /// Logical processors the process is held to; none of them named, it runs on all.
    pub processors: Vec<usize>,
}

/// The name of the binary in a release, C# or Rust.
fn binary_of(server: &Path) -> Result<PathBuf> {
    if server.is_file() {
        return Ok(server.to_path_buf());
    }
    for name in ["Ameto.Server.exe", "Ameto.Server", "ameto.exe", "ameto"] {
        let path = server.join(name);
        if path.is_file() {
            return Ok(path);
        }
    }
    bail!("no server binary in {}", server.display())
}

/// The settings every server of the bench runs with: nothing that asks the network, and nobody's defaults.
///
/// The terms are as long as they can be: the data of the bench is as old as it is, and a term passed between two runs would be a
/// difference that is not one.
pub fn own_settings(port: u16) -> Vec<(String, String)> {
    let mut all: Vec<(&str, String)> = vec![
        ("Ameto__Auth__AdminPassword", ADMIN_PASSWORD.into()),
        ("Ameto__Updates__Enabled", "false".into()),
        ("Ameto__Replication__Enabled", "true".into()),
        ("Ameto__Replication__Secret", REPLICATION_SECRET.into()),
        ("Ameto__Replication__LocalAddress", format!("http://127.0.0.1:{port}")),
        ("Ameto__Replication__ProbeInterval", "01:00:00".into()),
        ("Ameto__RamTargetPercent", "99".into()),
        ("Ameto__PublicUrl", "https://ameto.example.com".into()),
        ("Ameto__Auth__Google__ClientId", "bench-client".into()),
        ("Ameto__Auth__Google__ClientSecret", "bench-client-secret".into()),
        ("DOTNET_GCConserveMemory", "5".into()),
    ];
    for level in ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal", "Metrics", "Traces"] {
        all.push((
            match level {
                "Verbose" => "Ameto__Retention__VerboseDays",
                "Debug" => "Ameto__Retention__DebugDays",
                "Information" => "Ameto__Retention__InformationDays",
                "Warning" => "Ameto__Retention__WarningDays",
                "Error" => "Ameto__Retention__ErrorDays",
                "Fatal" => "Ameto__Retention__FatalDays",
                "Metrics" => "Ameto__Retention__MetricsDays",
                _ => "Ameto__Retention__TracesDays",
            },
            "36500".into(),
        ));
    }
    all.into_iter().map(|(k, v)| (k.to_string(), v)).collect()
}

/// The first administrator of every data directory of the bench. Test data, for servers on this machine alone.
pub const ADMIN_PASSWORD: &str = "bench-admin-password-1";
pub const REPLICATION_SECRET: &str = "bench-replication-secret";

pub struct Server {
    child: Child,
    pub launch: Launch,
    log: PathBuf,
    /// The time from the start of the process to its first answer.
    pub started_in: Duration,
    _job: sys::Job,
}

impl Server {
    /// Starts the server and waits until `/health` answers.
    pub async fn start(launch: Launch) -> Result<Self> {
        if std::net::TcpStream::connect(("127.0.0.1", launch.port)).is_ok() {
            bail!("port {} is taken by another program", launch.port);
        }
        let binary = std::path::absolute(binary_of(&launch.server)?)?;
        std::fs::create_dir_all(&launch.data)?;
        let log = with_suffix(&launch.data, ".log");
        let out = std::fs::File::create(&log).with_context(|| log.display().to_string())?;

        let mut command = Command::new(&binary);
        command
            .current_dir(&launch.data)
            .stdin(Stdio::null())
            .stdout(out.try_clone()?)
            .stderr(out)
            .env("Ameto__DataDirectory", &launch.data)
            .env("Ameto__HttpPort", launch.port.to_string())
            .env("Ameto__OtlpGrpcPort", launch.grpc_port.to_string());
        for (name, value) in own_settings(launch.port).iter().chain(&launch.settings) {
            command.env(name, value);
        }
        let begun = Instant::now();
        let child = sys::spawn(&mut command, &launch.processors).with_context(|| format!("cannot start {}", binary.display()))?;
        let job = sys::Job::hold(&child)?;
        let mut server = Self { child, launch, log, started_in: Duration::ZERO, _job: job };

        let mut client = Client::new(server.launch.port);
        loop {
            if let Ok(answer) = client.send(&Call::get("/health")).await
                && answer.is_success()
            {
                break;
            }
            if let Some(status) = server.child.try_wait()? {
                bail!("the server ended at its start with {status}:\n{}", server.last_lines(25));
            }
            if begun.elapsed() > START {
                bail!("no answer from the server within {} s:\n{}", START.as_secs(), server.last_lines(25));
            }
            tokio::time::sleep(Duration::from_millis(50)).await;
        }
        server.started_in = begun.elapsed();
        Ok(server)
    }

    /// What the process itself holds, in bytes: private bytes on Windows, private pages of memory on Linux.
    pub fn private_bytes(&self) -> Result<u64> {
        sys::private_bytes(self.child.id())
    }

    /// Processor time the process has used since its start.
    pub fn processor_time(&self) -> Result<Duration> {
        sys::processor_time(self.child.id())
    }

    pub fn last_lines(&self, count: usize) -> String {
        let text = std::fs::read(&self.log).map(|b| String::from_utf8_lossy(&b).into_owned()).unwrap_or_default();
        let lines: Vec<&str> = text.lines().collect();
        lines[lines.len().saturating_sub(count)..].join("\n")
    }

    /// Asks the server to end, as the service manager does, and waits for it.
    pub fn stop(mut self) -> Result<()> {
        sys::ask_to_end(self.child.id())?;
        let begun = Instant::now();
        loop {
            if self.child.try_wait()?.is_some() {
                return Ok(());
            }
            if begun.elapsed() > STOP {
                self.child.kill()?;
                self.child.wait()?;
                bail!("the server did not end within {} s and was stopped by force", STOP.as_secs());
            }
            std::thread::sleep(Duration::from_millis(20));
        }
    }

    /// Ends the process at once, as a crash does: what was only in its memory is gone, its logs stay as they are.
    pub fn kill(mut self) -> Result<()> {
        self.child.kill()?;
        self.child.wait()?;
        Ok(())
    }
}

impl Drop for Server {
    fn drop(&mut self) {
        // Already ended after `stop` or `kill`: then there is nothing to do, and the error says just that.
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// Holds the bench itself to some processors; none of them named, it stays on all.
pub fn hold_to(processors: &[usize]) -> Result<()> {
    if processors.is_empty() { Ok(()) } else { sys::hold_to(processors) }
}

/// `dir` with something added to its last name: a place beside it, not in it.
pub fn with_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut name: OsString = path.file_name().unwrap_or_default().to_os_string();
    name.push(suffix);
    path.with_file_name(name)
}

#[cfg(windows)]
use windows as sys;
#[cfg(windows)]
pub use windows::send_ctrl_c;

#[cfg(windows)]
mod windows {
    use std::os::windows::io::AsRawHandle;
    use std::os::windows::process::CommandExt;
    use std::process::{Child, Command};
    use std::time::Duration;

    use anyhow::{Result, bail};
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE};
    use windows_sys::Win32::System::Console::{
        AttachConsole, CTRL_C_EVENT, FreeConsole, GenerateConsoleCtrlEvent, SetConsoleCtrlHandler,
    };
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
        JobObjectExtendedLimitInformation, SetInformationJobObject,
    };
    use windows_sys::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS, PROCESS_MEMORY_COUNTERS_EX};
    use windows_sys::Win32::System::Threading::{
        CREATE_NO_WINDOW, GetCurrentProcess, GetProcessAffinityMask, GetProcessTimes, OpenProcess,
        PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_VM_READ, SetProcessAffinityMask,
    };

    fn last_error<T>(what: &str) -> Result<T> {
        bail!("{what}: {}", std::io::Error::last_os_error())
    }

    /// A console of its own, without a window: what `ask_to_end` needs. A shell may have started the bench deaf to Ctrl+C, and
    /// the server would get that from it: so the bench hears it again first.
    ///
    /// A server counts its processors as it starts, so it has to be held to them from its first moment: it takes them over from
    /// the bench, which goes there for that time.
    pub fn spawn(command: &mut Command, processors: &[usize]) -> Result<Child> {
        // SAFETY: no handler is given, only the flag that children take over is cleared.
        unsafe { SetConsoleCtrlHandler(None, 0) };
        command.creation_flags(CREATE_NO_WINDOW);
        if processors.is_empty() {
            return Ok(command.spawn()?);
        }
        let (mut own, mut all) = (0usize, 0usize);
        // SAFETY: the handle of this process is always open, and both places live through the call.
        if unsafe { GetProcessAffinityMask(GetCurrentProcess(), &mut own, &mut all) } == 0 {
            return last_error("GetProcessAffinityMask");
        }
        hold_to(processors)?;
        let child = command.spawn();
        set_mask(own)?;
        Ok(child?)
    }

    pub fn hold_to(processors: &[usize]) -> Result<()> {
        set_mask(processors.iter().fold(0, |mask, p| mask | 1 << p))
    }

    fn set_mask(mask: usize) -> Result<()> {
        // SAFETY: the handle of this process is always open.
        if unsafe { SetProcessAffinityMask(GetCurrentProcess(), mask) } == 0 {
            last_error("SetProcessAffinityMask")
        } else {
            Ok(())
        }
    }

    /// Ends the server together with the bench, however the bench ends.
    pub struct Job(HANDLE);

    // SAFETY: a job's handle may be used and closed from any thread.
    unsafe impl Send for Job {}

    impl Job {
        pub fn hold(child: &Child) -> Result<Self> {
            // SAFETY: no name and default security; the handle is checked and closed by `Drop`.
            let job = unsafe { CreateJobObjectW(std::ptr::null(), std::ptr::null()) };
            if job.is_null() {
                return last_error("CreateJobObject");
            }
            let job = Self(job);
            // SAFETY: a plain structure of numbers, all zero is "no limit".
            let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            // SAFETY: the pointer and the size are those of `limits`, which lives through the call.
            let set = unsafe {
                SetInformationJobObject(
                    job.0,
                    JobObjectExtendedLimitInformation,
                    std::ptr::from_ref(&limits).cast(),
                    size_of_val(&limits) as u32,
                )
            };
            // SAFETY: both handles are open: the job's is held by `job`, the process's by `child`.
            if set == 0 || unsafe { AssignProcessToJobObject(job.0, child.as_raw_handle()) } == 0 {
                return last_error("the job of the server");
            }
            Ok(job)
        }
    }

    impl Drop for Job {
        fn drop(&mut self) {
            // SAFETY: the handle was opened by `hold` and is closed once.
            unsafe { CloseHandle(self.0) };
        }
    }

    struct Process(HANDLE);

    impl Process {
        fn open(id: u32, access: u32) -> Result<Self> {
            // SAFETY: the handle is checked and closed by `Drop`.
            let handle = unsafe { OpenProcess(access, 0, id) };
            if handle.is_null() { last_error("OpenProcess") } else { Ok(Self(handle)) }
        }
    }

    impl Drop for Process {
        fn drop(&mut self) {
            // SAFETY: opened by `open`, closed once.
            unsafe { CloseHandle(self.0) };
        }
    }

    pub fn private_bytes(id: u32) -> Result<u64> {
        let process = Process::open(id, PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ)?;
        // SAFETY: a plain structure of numbers.
        let mut counters: PROCESS_MEMORY_COUNTERS_EX = unsafe { std::mem::zeroed() };
        let size = size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32;
        counters.cb = size;
        // SAFETY: the function takes the longer structure by the size it is given (its documentation says so).
        let read =
            unsafe { GetProcessMemoryInfo(process.0, std::ptr::from_mut(&mut counters).cast::<PROCESS_MEMORY_COUNTERS>(), size) };
        if read == 0 { last_error("GetProcessMemoryInfo") } else { Ok(counters.PrivateUsage as u64) }
    }

    pub fn processor_time(id: u32) -> Result<Duration> {
        let process = Process::open(id, PROCESS_QUERY_LIMITED_INFORMATION)?;
        let zero = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        let (mut created, mut ended, mut kernel, mut user) = (zero, zero, zero, zero);
        // SAFETY: four places for four times, all alive through the call.
        if unsafe { GetProcessTimes(process.0, &mut created, &mut ended, &mut kernel, &mut user) } == 0 {
            return last_error("GetProcessTimes");
        }
        let ticks = |t: FILETIME| u64::from(t.dwHighDateTime) << 32 | u64::from(t.dwLowDateTime);
        Ok(Duration::from_nanos((ticks(kernel) + ticks(user)) * 100))
    }

    /// Ctrl+C goes to everybody on a console, and a process can be on one only. So the bench starts itself once more: the
    /// helper leaves its console, joins the server's and sends it there.
    pub fn ask_to_end(id: u32) -> Result<()> {
        let status =
            Command::new(std::env::current_exe()?).args(["ctrl-c", &id.to_string()]).creation_flags(CREATE_NO_WINDOW).status()?;
        if !status.success() {
            bail!("the server could not be asked to end");
        }
        Ok(())
    }

    /// What the helper of `ask_to_end` does.
    pub fn send_ctrl_c(id: u32) -> Result<()> {
        // SAFETY: calls without pointers to anything of ours; the helper's own console is not used again.
        unsafe {
            FreeConsole();
            if AttachConsole(id) == 0 {
                return last_error("AttachConsole");
            }
            SetConsoleCtrlHandler(None, 1);
            if GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0) == 0 {
                return last_error("GenerateConsoleCtrlEvent");
            }
        }
        // The event is given to the helper as well, by a thread of its own: it ends after it, not before.
        std::thread::sleep(Duration::from_millis(50));
        Ok(())
    }
}

#[cfg(target_os = "linux")]
use unix as sys;

#[cfg(target_os = "linux")]
mod unix {
    use std::os::unix::process::CommandExt;
    use std::process::{Child, Command};
    use std::time::Duration;

    use anyhow::{Context, Result, bail};

    /// A server counts its processors as it starts, so it is held to them before its first instruction.
    pub fn spawn(command: &mut Command, processors: &[usize]) -> Result<Child> {
        let set = (!processors.is_empty()).then(|| set_of(processors));
        // SAFETY: `prctl` and `sched_setaffinity` are plain system calls, and no memory is taken between fork and exec.
        unsafe {
            command.pre_exec(move || {
                // The server ends with the bench, however the bench ends.
                libc::prctl(libc::PR_SET_PDEATHSIG, libc::SIGKILL);
                match &set {
                    Some(set) if libc::sched_setaffinity(0, size_of::<libc::cpu_set_t>(), set) != 0 => {
                        Err(std::io::Error::last_os_error())
                    }
                    _ => Ok(()),
                }
            });
        }
        Ok(command.spawn()?)
    }

    fn set_of(processors: &[usize]) -> libc::cpu_set_t {
        // SAFETY: a set of bits, all zero is the empty one; every index is below the size of the set.
        unsafe {
            let mut set: libc::cpu_set_t = std::mem::zeroed();
            for &p in processors.iter().filter(|&&p| p < libc::CPU_SETSIZE as usize) {
                libc::CPU_SET(p, &mut set);
            }
            set
        }
    }

    /// Every thread the bench has; those it starts later take it over.
    pub fn hold_to(processors: &[usize]) -> Result<()> {
        let set = set_of(processors);
        for task in std::fs::read_dir("/proc/self/task")? {
            let Ok(id) = task?.file_name().to_string_lossy().parse::<libc::pid_t>() else { continue };
            // SAFETY: the set lives through the call; a thread that ended meanwhile is an error, and no harm.
            if unsafe { libc::sched_setaffinity(id, size_of::<libc::cpu_set_t>(), &set) } != 0 {
                bail!("sched_setaffinity: {}", std::io::Error::last_os_error());
            }
        }
        Ok(())
    }

    /// On Linux the process is bound to the bench in `spawn`.
    pub struct Job;

    impl Job {
        #[allow(clippy::unnecessary_wraps)]
        pub fn hold(_: &Child) -> Result<Self> {
            Ok(Self)
        }
    }

    /// `Private_Clean` and `Private_Dirty` of the whole process, and what of it was put out to swap.
    pub fn private_bytes(id: u32) -> Result<u64> {
        let text = std::fs::read_to_string(format!("/proc/{id}/smaps_rollup"))?;
        let mut sum = 0;
        for line in text.lines() {
            if let Some((name, rest)) = line.split_once(':')
                && matches!(name, "Private_Clean" | "Private_Dirty" | "Private_Hugetlb" | "SwapPss")
            {
                sum += rest.trim().trim_end_matches(" kB").trim().parse::<u64>().context("smaps_rollup")? * 1024;
            }
        }
        Ok(sum)
    }

    pub fn processor_time(id: u32) -> Result<Duration> {
        let text = std::fs::read_to_string(format!("/proc/{id}/stat"))?;
        // The name in parentheses may hold spaces: the fields are counted from behind it, state is the third of them all.
        let rest = text.rsplit_once(')').context("stat")?.1;
        let fields: Vec<&str> = rest.split_whitespace().collect();
        let ticks: u64 = fields[11].parse::<u64>()? + fields[12].parse::<u64>()?;
        // SAFETY: no pointers.
        let second = unsafe { libc::sysconf(libc::_SC_CLK_TCK) } as u64;
        Ok(Duration::from_nanos(ticks * 1_000_000_000 / second))
    }

    pub fn ask_to_end(id: u32) -> Result<()> {
        // SAFETY: a signal to the child we started and have not waited for, so the number is still its own.
        if unsafe { libc::kill(id as libc::pid_t, libc::SIGTERM) } != 0 {
            bail!("SIGTERM: {}", std::io::Error::last_os_error());
        }
        Ok(())
    }
}
