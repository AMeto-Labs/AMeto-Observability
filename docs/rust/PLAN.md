# The server in Rust: plan

Status: approved by the owner on 2027-01-02, with a stop after part 3: there he decides on the measured figures whether the work goes on.
Release: v1.1.3. Base: v1.1.2 (`c4b3d3dc`).

## What is rewritten, and what stays

| | lines now | |
|---|---|---|
| Server, `src/` without the sink | 160 600 C# | rewritten |
| Tests, `tests/` without the sink's | 246 800 C# | ported by meaning, see "How it is checked" |
| Client, `client/` | 65 600 TypeScript | stays as it is |
| `Serilog.Sinks.Ameto` | 1 400 C# | stays C#: it is a library for .NET programs |
| Installers, Docker file, workflows | | changed in part 10 |

Aim: the memory of the process. v1.1.2 holds about 150 MB of private bytes under the test load, 53-58 MB of them garbage and holes of the collector.
70-90 MB for Rust is an ESTIMATE. Part 3 replaces it with a measurement.

## Rules for the whole work

1. **The files on disk do not change.** The Rust server writes the formats v1.1.2 writes. So v1.1.2 can be put back over the same directory at any
   time, and the two servers can be compared on the same data.
2. **It reads everything v1.1.2 reads**, older versions too. The built-in update offers the newest release whatever is installed, so a server of
   v1.0.x will come straight to this one.
3. **The outside does not change**: paths, JSON, status codes, query languages, `config.yml`, environment variables, roles, MCP tools. The client is
   not touched, and its tests are run against the Rust server.
4. **The C# server stays in the tree and keeps being built until part 11.** Nothing is published from half of the work.
5. New features wait. A fix that cannot wait goes out as v1.1.2.1 from `main`, and the release branch takes it in; a fix of behaviour is then made in
   both servers.

## The old files: what was checked

Read in the source of v1.1.2; not yet tried with Rust code.

| What | Versions v1.1.2 reads | Made of | Note for Rust |
|---|---|---|---|
| Log segment `.seg` | 8; 4-7 through the background migration | pages (`AMPG` 1), index (`APIX` 3), zstd, CRC32C, MessagePack; 4-7: LZ4 blocks | the largest piece, 9 200 lines with the index |
| Log WAL `.wal`, template journal | 6; 3-5 on recovery; `AMTJ` 1 | mapped file, CRC32C | entries of v3 have no checksum |
| Metric file `.mts` | 3 and 2 (v1 is deleted on load) | LZ4 in the small frame of the K4os "pickler", MessagePack | that frame is not a standard: written anew |
| Metric WAL | 2 and 1 | mapped file, CRC32C | a move of entries cut short by a crash has to be finished |
| Trace segment `.trc`, manifest | 5; another version is left untouched and named | pages, zstd, CRC32C | the second largest, 9 500 lines |
| Span log | 5, with its mark; `spans.wal` 1-3 of earlier releases | CRC32C | 1-3 are read once, at the first start |
| `Ameto.db` | 25 tables, migrated in place | SQLite | the same library, read as it is |
| `counts.db` | 1 | SQLite | a cache: may be built anew |
| Secrets, passwords, sessions | | AES-GCM, PBKDF2-SHA256 (200 000), HMAC-SHA256, HKDF, JWT | all standard; nobody has to sign in again |

- **Nothing of .NET alone was found in the files**: no `BinaryFormatter`, no `string.GetHashCode`. To be proved by part 1, not by reading.
- **Three rules of .NET are in them**, and have to be repeated exactly: the table of letter cases (`CaseFold`, with its fingerprint), the text of a
  floating-point number (`"R"`), and the number forms an index holds, those of hosts with another culture among them.
- **The tests keep only ONE real file of an old release** (a log segment). Part 1 makes the rest by running the released builds.

## Where the two can differ in what a user sees

- **Regular expressions.** .NET and Rust have different dialects: `\Z`, subtraction of character classes, look-around, back references. Filters, TraceQL,
  alerts and the masking rules use them. Every pattern of the tests goes through both; what Rust lacks is translated, or refused with a clear message.
- **Dates, numbers and escapes in JSON.** Compared byte by byte on the whole API.
- **Mail and TLS.** Another TLS library: old mail servers may be refused where .NET accepted them. Tried against the same servers.
- **Case of letters outside ASCII** in filters: the table above, not Rust's own.
- **The 32-bit Windows build** maps files into a small address space; the limits of v1.1.2 are kept.

## Where the code goes

A cargo workspace in `server/`, beside `src/`. The bench is its first crate, in Rust as well, because it has to outlive the C# server.

## Parts

Each is one or more pull requests into `release/v1.1.3`. "Gate" is what has to be true before the next part starts.

| # | Part | Gate |
|---|---|---|
| 1 | **The bench.** A program that starts any server binary over a copy of a data directory, sends the same requests, and compares the answers, the files and the memory. Data directories written by v1.0.7.x, v1.1.0 and v1.1.2, with their expected answers | C# against C# gives no difference |
| 2 | **Reading.** All the formats of the table above, old ones too; a program that checks a whole directory | every event, span and point equal, on all the directories; a damaged file is named and never crashes it |
| 3 | **Logs, whole:** WAL, memory tier, segments, index, merging, retention, deletion, the filter language, `from … select`, native and OTLP ingest over HTTP and gRPC, live tail | the bench is green for logs; **memory and speed measured against v1.1.2, and the owner decides whether the work goes on** |
| 4 | **Metrics:** WAL, files, rewriting, limits, queries, expressions, heat maps | bench green for metrics |
| 5 | **Traces:** span log, segments, merging, TraceQL, stats, flame graph | bench green for traces |
| 6 | **Sign-in and settings:** users, roles, keys, sessions, Google and Microsoft, saved queries, `config.yml`, limits | `docs/ROLES.md` checked row by row |
| 7 | **Alerts:** rules, groups, silences, drafts, all the channels | the same series of events gives the same letters |
| 8 | **MCP** with masking | the same questions give the same masked answers |
| 9 | **Replication** | a C# node and a Rust node in one cluster |
| 10 | **Delivery:** Linux, Docker, both Windows installers, the service, self-update, the way back to v1.1.2 | an update and a way back tried on Linux, in Docker, on Windows 11 and on Server 2016 |
| 11 | **Changing over:** the client's tests and a long run over both servers side by side; the C# server leaves the tree; `CLAUDE.md` is changed | the owner's word on the release |

Parts 4 to 9 stand on part 3. 4 and 5 touch different files and can go at the same time.

## How it is checked

- 99 files of the integration tests reach into the insides of the server, so the suite cannot simply be pointed at another binary. Two
  things take its place: the bench (part 1), which sees only the outside, and the tests of each engine, ported with that engine.
- A list is kept of every C# test class: ported, covered by the bench, or not needed in Rust, with the reason. The release waits until none is open.
- Files the Rust server wrote are read by v1.1.2, in every part that writes.
- Cuts of power: both WALs are cut at every byte of a short log, as the C# tests do now.

## What is needed on this PC

The C++ build tools, Docker and Rust (`rustup`, stable 1.101.0) are here; 122 GB are free on D:.

## Not known yet

- How much memory it will take: part 3.
- How long it will take: said after part 3, when there is a pace to count from.
