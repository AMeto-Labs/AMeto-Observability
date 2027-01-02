# The bench

`server/bench` is a program that sees an Ameto server only from outside: its process, its HTTP and gRPC, its files. So the same
program runs against the C# server and against the one in Rust, and it says three things:

1. **whether they answer the same**: `compare` starts each over a copy of the same data directory, asks both the same 1 400
   questions and compares the answers byte by byte;
2. **whether the new one reads the old files**: seven data directories written by released builds are kept in the repository,
   with the answers v1.1.2 gives over each;
3. **what they cost**: `load` measures memory, ingest and the time of answers of two servers under the same load.

Everything it sends is invented. It starts servers of its own, on ports and in directories of its own, and ends only those. They
get the bench as their proxy, so nothing of a run leaves the machine.

## What is needed

Rust (the version is in `server/rust-toolchain.toml`, `rustup` fetches it) and a server to look at. A `--server`, `--a` or `--b`
is a server's binary or the directory it lies in. Released builds of the C# server:

```
bash server/bench/scripts/get-release.sh D:/ameto-bench/releases v1.1.2 v1.1.1
cargo build --release --manifest-path server/Cargo.toml
```

The commands below are of `server/target/release/ameto-bench`; `--help` of each says the rest. `--work` is a directory for the
copies, made anew by every run (only one the bench has made itself is ever emptied), `--port` the first port.

## Comparing two servers

```
ameto-bench compare --a <v1.1.2> --b <the other> --directory server/bench/fixtures/* --work D:/ameto-bench/work
ameto-bench compare --a <the other>              --directory server/bench/fixtures/* --work D:/ameto-bench/work
```

- With `--b` both servers are started, one after the other on the same port and the same path, so neither stands in an answer as
  a difference. The whole list is asked.
- Without `--b` the answers of v1.1.2 that lie beside each directory take its place. What bears the time of this day is left out
  then: events sent during the run, alerts about them, the pages of the client.
- A comparison of one directory takes about a minute and a half with two servers, less than one against the kept answers.
- It ends with 1 when anything differs, and shows each place with what stands on both sides.

**A copy is taken of every directory**, and the server is killed at the end: the directories stay as they were.

### What is asked

The list is `server/bench/src/list/`: what only reads comes first, then what changes settings, sends telemetry, deletes.
It has every endpoint of `src/**/*EndpointMapper.cs` and `Auth/*Endpoints.cs`, every query parameter their handlers take, every
MCP tool, the filter language, `from … select`, TraceQL, metric expressions, what is refused and how, and every route asked by
everybody who may not. Three tests keep it whole: they read the routes, the parameters and the tools out of the C# sources and
fail when one of them has no request. **A new endpoint therefore needs its line in the list** in the pull request that adds it.

After a change of the list or of the seed the kept answers have to be made again (`scripts/keep.sh`, below); a test fails until
they are.

### What may differ

`ameto-bench masks` prints the whole list: the request, the place in its answer, what stands there, and why two equal servers do
not agree on it. It lives in `server/bench/src/masks.rs`. A masked value is still looked at: a time has to be a time of this run in the same
form, a number a number, and of a sum only the digits after the twelfth may move. Everything else, the order of fields, the form of
numbers and every escape among it, is compared as it was written.

A mask is for what two *equal* servers disagree on. Where the Rust server is different for a good reason, that reason belongs in the
pull request and in the notes of the release, and only then in this list.

### Whether it sees anything

```
ameto-bench plant --server <v1.1.2> --directory server/bench/fixtures/v1.1.2 --work D:/ameto-bench/work
```

spoils every answer in four ways (a number written otherwise, an element lost, two in another order, a wrong status) and names
those the comparison would not have seen. Only places under a mask may be among them.

## The kept directories

`server/bench/fixtures/<release>/`: `data.zip` is the data directory, `bench.json` says what was sent, which ids it made, what the
release refused and which files it left, `answers.jsonl.gz` holds the answers of v1.1.2. Each was made by sending the released
build six hours of a made-up shop (2 November 2026), ending it, starting it again, sending the last hour and killing it: so both the
files and the write-ahead logs are of that release.

| Directory | `.seg` | log WAL | `.mts` | metric WAL | `.trc` | span log |
|---|---|---|---|---|---|---|
| v1.0.2 | 4 | 2 | 2 | none | 2 | none |
| v1.0.7.37 | 5 | 3 | 3 | 1 | 3 | `spans.wal` 1 |
| commit `1879538a` | 6 | 3 | 3 | 1 | 3 | `spans.wal` 1 |
| v1.0.7.65 | 7 | 4 | 3 | 1 | 3 | `spans.wal` 2 |
| v1.0.7.84 | 7 | 5 | 3 | 2 | 4 | `spans.wal` 3 |
| v1.0.7.180 | 8 | 6 | 3 | 2 | 5 | `spans.wal` 3 |
| v1.1.2 | 8 | 6 | 3 | 2 | 5 | span log 5 |

Log WAL 2 and trace segments 2 to 4 are older than v1.1.2 reads: the kept answers hold what it does with them.

`ameto-bench inspect <directory>` says the versions of any data directory, read from the files themselves.

### Which release writes which version

Found by running the released builds and looking at their files, not by reading the sources.

| Format | Version | Written by |
|---|---|---|
| log segment `.seg` | 4 | v1.0.0 to v1.0.2 |
| | 5 | v1.0.3 to v1.0.7.37 |
| | 6 | **no release**, see below |
| | 7 | v1.0.7.38 to v1.0.7.161 |
| | 8 | v1.0.7.162 and later |
| log WAL | 2 | to v1.0.2 |
| | 3 | v1.0.3 to v1.0.7.47 |
| | 4 | v1.0.7.48 to v1.0.7.78 |
| | 5 | v1.0.7.79 to v1.0.7.84 |
| | 6 | v1.0.7.85 and later |
| metric file `.mts` | 2 | to v1.0.7.8 |
| | 3 | v1.0.7.9 and later |
| metric WAL | 1 | v1.0.7.28 to v1.0.7.65, none before |
| | 2 | v1.0.7.66 and later |
| trace segment `.trc` | 2 | to v1.0.7.9 |
| | 3 | v1.0.7.10 to v1.0.7.179 |
| | 4 | v1.0.7.56 to v1.0.7.179, and only with `Ameto:Traces:SegmentFormatV4=true` |
| | 5 | v1.0.7.180 and later |
| `spans.wal` | 1 | v1.0.7.28 to v1.0.7.61, none before |
| | 2 | v1.0.7.62 to v1.0.7.72 |
| | 3 | v1.0.7.73 to the last v1.0.7 |
| span log | 5 | v1.1.0 and later |

**What no released build makes:**

- **Log segments of version 6.** They were written only between two releases, by commits of 30 July 2026. The kept directory comes from
  a build of one of them:

  ```
  git archive 1879538a | tar -x -C <somewhere>
  dotnet publish <somewhere>/src/Ameto.Server -c Release -r win-x64 --self-contained -o <releases>/commit-1879538a
  ```

- **`.mts` of version 1.** No released build writes it, and v1.1.2 deletes such a file when it finds one.
- **v1.0.0 cannot be used as it is**: its first password has to be changed before anything else, and the release has no endpoint for that.
  v1.0.2 writes the same formats.

### Making them again

```
bash server/bench/scripts/get-release.sh D:/ameto-bench/releases v1.0.2 v1.0.7.37 v1.0.7.65 v1.0.7.84 v1.0.7.180 v1.1.2
bash server/bench/scripts/keep.sh server/target/release/ameto-bench D:/ameto-bench/releases D:/ameto-bench/kept server/bench/fixtures
```

Fourteen minutes: two of the servers wait for the roll-up of metrics, which comes every five. When only the list of requests was changed,
`ameto-bench keep` over the directories that are there is enough: a minute.

### Other directories

```
ameto-bench seed --server <release> --release v1.1.2 --to D:/ameto-bench/fresh --fresh
ameto-bench seed --server <release> --release v1.1.2 --to D:/ameto-bench/big   --fresh --scale 50
```

`--fresh` lets the data end now and not in November: retention, "the last hour" and new kinds of events work over it. `--scale` sends that
many times as much. Neither is kept in the repository.

## Memory and speed

```
ameto-bench load --a <v1.1.2> --b <the other> --work D:/ameto-bench/work
```

Ten minutes of load and one of rest. Separate processes on processors of their own disagree with their own copy by 3 to 68 %, so here:

- all servers share the **same** logical processors (`--servers-on`, `4-7` by default; the bench keeps to `8-11`), and have the same
  settings; on a processor with fast and slow cores name fast ones;
- each request goes to each server by turns, and the one who begins changes with every request; the time compared is the median of
  the ratios *of the same request*, so what slowed both down is out of it;
- a third server, a copy of A, goes through all of it: **what it differs by is the noise of this run**, printed in the last line, and a
  difference below it is none.

The load is heavy on purpose: every step carries five seconds of telemetry of twelve services, and steps follow each other without a pause, so
in ten minutes every store flushes, merges and rolls up many times. Nothing else may run meanwhile. `--seconds 60` shows the speed, but not yet the
level the memory comes to.

What is read: private bytes of the process (Windows) or its private pages (Linux), once a second; processor time; the time of every request.

@@LOAD@@

## In CI

The jobs `feature-server` of `feature.yml` and `rust` of `tests.yml` check the format, clippy and the tests of `server/` on Linux and Windows, only when
something in `server/` has changed. So a new C# endpoint without its line in the list is not seen in its own pull request, but in the one of the release.
The tests hold the list, the kept directories and [TESTS.md](TESTS.md) whole; **the comparison of two servers is run
by hand**, before a part of the plan is called done.

## What the bench does not see

- **Replication** between nodes, **updates and installers**: parts 9 and 10 need checks of their own. The endpoints of both are asked, the work behind
  them is not seen.
- **Signing in with Google or Microsoft** to its end: the address the browser is sent to is compared, what comes back from the provider is not.
- **Other settings**: `Ameto:BasePath`, tracing turned off, limits of memory close to their end, a full disk.
- **Time**: what the server does after hours (retention, a rule that fires, repeats and is resolved) is seen only where an endpoint
  starts it at once.
- **Many clients at a time.** The list is asked one by one, and so is the load.
- **Mail over TLS, old mail servers**: letters go to a server of the bench without TLS.
- **The user interface.** Its own tests run against the Rust server in part 11.

[TESTS.md](TESTS.md) says of every C# test whether the bench takes its place.
