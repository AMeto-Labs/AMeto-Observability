# Span engine baseline, before the storage rework

Measured 2026-12-25 on `main` at `0a861eb6` (segment format v3). This is what a new storage of spans is
compared with: what ingest, flush and merge cost, what the files weigh, and what 34 fixed reads take and
answer. The engine that came of it is measured [further down](#the-columnar-format-v5-measured-2027-01-01).

```
dotnet run -c Release --project tests/Ameto.Perf -- trace-baseline --spans 1000000 --corpus spans.bin --out result.json
… --against earlier.json     also compares the answers, and exits 1 when one differs or a read is not in both
```

`--corpus` makes the file the first time and reads it from then on, so every run has the same bytes.

## Conditions

- Intel Core i7-12700, 20 logical cores, Windows 11, .NET 11.0.1, Release, Workstation GC as in the server.
- No build and no other test was running. Before each run the machine had to be under 15 % of load three
  times in a row; during the runs everything else took 1.7 cores, median (idle containers 0.2, the
  antivirus 0.1).
- Each run is a process of its own. The tables and the result files hold the median of five runs (A, B) or
  three (C), figure by figure. From the slowest run to the fastest, a phase's CPU per span moved by 18 % of
  that median in the middle case and by 63 % at most; a read of a millisecond and more by 16 % and 136 %.
- The most uncertain figure is the CPU of ingest: it is read off a clock that moves in steps of 15.6 ms
  around windows of a few hundredths of a millisecond. Ingest here is one thread that never waits, so its
  wall clock says the same with a third to a half less spread: 1.37 (A), 2.62 (B) and 1.73 (C) µs a span.
- The engine is driven in-process through the OTLP/protobuf decoder, the ring and the drainer: no HTTP, no
  JSON output.
- The OS page cache is warm. Each read is asked once before it is timed.

| Corpus | Spans | Traces | Over | Flushes | Stands for |
|---|---|---|---|---|---|
| A | 990,290 | 120,361 | 24 h | 284 | a server with some 11 spans a second, a day of it |
| B | 195,627 | 24,054 | 120 h | 374 | a small server: flushes by age, many small files |
| C | 990,290 | 120,361 | 1.5 h | 49 | a busy server: flushes by count |

A and B are flushed by age, as a server does it: five minutes after a tier's first span when it holds 500, an
hour after it whatever it holds. C is flushed at 20,000 spans, which is the tool's own threshold
(`--flush-spans`): a server flushes at 50,000 spans or once the tier has its share of the memory, and the
smaller the host, the sooner that is.

The spans are made (`SpanCorpus`, seed 42): a small shop of eight .NET services with 14 instances, eight
resource attributes on each, HTTP, SQL, Redis and message spans, about 8 spans a trace and a few traces of
hundreds. No real span files were at hand, so a size here is of these spans and not a promise for others.

## Size, bytes per span

| Corpus | Files | Total | Spans | Trace index in the file | `.tix` | `.tracesum` | Blooms | `.stats`, `.svcgraph` | The rest |
|---|---|---|---|---|---|---|---|---|---|
| A, after flush | 284 | 58.8 | 42.2 | 6.3 | 2.2 | 6.1 | 1.2 | 0.6 | 0.1 |
| A, after merge | 3 | 56.8 | 41.3 | 6.2 | 2.2 | 5.9 | 1.0 | 0.1 | 0.0 |
| B, after flush | 374 | 70.6 | 46.4 | 6.4 | 2.4 | 8.3 | 2.0 | 4.1 | 1.0 |
| B, after merge | 6 | 58.4 | 41.4 | 6.3 | 2.2 | 7.4 | 1.0 | 0.1 | 0.0 |
| C, after flush | 49 | 58.0 | 42.4 | 6.2 | 2.4 | 5.7 | 1.0 | 0.2 | 0.1 |
| C, after merge | 2 | 57.2 | 41.8 | 6.2 | 2.4 | 5.7 | 1.0 | 0.1 | 0.0 |

The rest is the names of a file's services and the manifest of the folder.

Bytes written to disk by flush and merge, without the write-ahead log: 2.0x (A), 2.2x (B), 2.0x (C) of the
final size.

## Write path

| Corpus | Phase | CPU µs/span | Allocated B/span | gen0/1/2 | GC pause ms | Peak private MB |
|---|---|---|---|---|---|---|
| A | ingest | 1.34 | 639 | 50/34/2 | 35 | 111 |
| A | flush | 6.01 | 1,439 | 96/94/72 | 69 | 111 |
| A | merge | 5.41 | 1,174 | 88/77/7 | 128 | 120 |
| B | ingest | 2.40 | 653 | 7/2/1 | 2 | 40 |
| B | flush | 22.52 | 3,674 | 136/114/112 | 62 | 40 |
| B | merge | 10.30 | 2,173 | 32/21/7 | 25 | 86 |
| C | ingest | 1.88 | 636 | 55/51/11 | 342 | 94 |
| C | flush | 4.54 | 530 | 38/38/32 | 96 | 93 |
| C | merge | 4.91 | 828 | 68/40/13 | 411 | 147 |

The store opens again in 13.2 ms (A), 13.3 ms (B), 13.3 ms (C). At rest it holds 0.15 MB of managed heap for
each of the three; what it adds to the private memory is below what the process moves by itself (between
-2.3 and +0.4 MB).

## Reads

Milliseconds, median, and kilobytes allocated by one read of corpus A. A page is 200 traces of a TraceQL
search and 500 rows of the trace list; a search asks for pages until it has 200, so it can return more.

| Read | Asked | Rows in A | A, ms | B, ms | C, ms | A, KB |
|---|---|---|---|---|---|---|
| trace, the newest | by its id | 6 | 0.57 | 0.39 | 0.98 | 75 |
| trace, of the middle | by its id | 21 | 0.54 | 0.97 | 1.61 | 96 |
| trace, the oldest | by its id | 6 | 0.23 | 0.23 | 0.24 | 72 |
| trace, the longest | by its id | 598 | 1.11 | 1.49 | 1.32 | 531 |
| trace, no such | by its id | 0 | <0.01 | 0.02 | <0.01 | 1 |
| ql, everything | `{ }` | 200 | 12.9 | 10.0 | 26.7 | 2,548 |
| ql, service | `{ service = "payments" }` | 200 | 27.7 | 23.9 | 26.6 | 2,552 |
| ql, errors | `{ status = error }` | 200 | 182 | 71.5 | 181 | 2,596 |
| ql, name | `{ name = "OrderService.Create" }` | 200 | 70.7 | 69.1 | 70.0 | 1,847 |
| ql, slow roots | `{ nestedSetParent < 0 && duration > 3s }` | 200 | 375 | 69.0 | 401 | 1,084 |
| ql, HTTP status | `{ .http.response.status_code = 502 }` | 200 | 379 | 69.9 | 380 | 2,791 |
| ql, attribute, common | `{ .db.system = "redis" }` | 200 | 35.6 | 33.2 | 36.7 | 2,716 |
| ql, attribute, one trace | `{ .order.id = 417144 }` | 1 | 784 | 156 | 919 | 7,051 |
| ql, attribute, a GUID | `{ .messaging.message.id = "0f1224cb-b2c7-4c1c-8976-a111a99047a9" }` | 1 | 7.30 | 6.44 | 7.23 | 1,360 |
| ql, attribute, no such | `{ .order.id = 1 }` | 0 | 811 | 150 | 906 | 6,448 |
| ql, number, few | `{ .order.total > 905 }` | 66 | 878 | 170 | 1,026 | 12,831 |
| ql, pattern | `{ .db.statement =~ ".*update .*payments.*status.*" }` | 200 | 119 | 112 | 128 | 3,249 |
| ql, or | `{ status = error \|\| .order.total > 905 }` | 368 | 236 | 231 | 278 | 2,358 |
| ql, and | `{ service = "orders" && name = "orders_db" && duration > 100ms }` | 17 | 386 | 73.3 | 395 | 472 |
| list, everything | `service any, status any, longer than 0 ms` | 500 | 16.1 | 2.11 | 27.5 | 9,587 |
| list, service | `service payments, status any, longer than 0 ms` | 500 | 15.2 | 1.50 | 26.4 | 9,596 |
| list, errors | `service any, status Error, longer than 0 ms` | 168 | 15.2 | 1.41 | 26.3 | 9,535 |
| list, slow | `service any, status any, longer than 3000 ms` | 68 | 15.0 | 1.40 | 27.1 | 9,519 |
| window, all of it | `statistics by service` | 8 | 0.06 | 0.11 | 0.04 | 7 |
| window, one hour | `statistics by service` | 8 | 4.59 | 2.15 | 2.55 | 6 |
| graph, all of it | `service graph` | 7 | 0.14 | 0.26 | 0.10 | 37 |
| graph, one hour | `service graph` | 7 | 4.43 | 2.13 | 2.48 | 19 |
| volume, all of it | `60 buckets` | 120,363 | 0.34 | 0.51 | 0.05 | 189 |
| errors by name | `{ status = error } by service, name` | 14 | 365 | 71.6 | 364 | 1,700 |
| from spans, count | `select count(*) as n from spans` | 1 | 1,604 | 255 | 1,668 | 919,262 |
| from spans, by service | `select @service, count(*) as n, p95(@duration) as ms from spans group by @service order by n desc` | 8 | 1,708 | 287 | 1,804 | 942,866 |
| from spans, by name, one service | `select @name, count(*) as n, p95(@duration) as ms from spans where @service = 'payments' group by @name order by n desc` | 5 | 475 | 87.1 | 498 | 58,454 |
| from spans, by attribute | `select db.statement, count(*) as n, p95(@duration) as ms from spans where db.system = 'mssql' group by db.statement order by n desc` | 17 | 1,814 | 331 | 1,897 | 582,395 |
| from spans, one order | `select count(*) as n from spans where order.id = 417144` | 1 | 1,199 | 214 | 1,153 | 588 |
| **all 34** | | | **11,543** | **2,505** | **12,283** | **2,594,442** |

## Two cores and a memory limit

292,356 spans over 7.3 hours (`--spans 300000 --hours 7.3`, 87 flushes) in a Linux container of two cores
(`docker run --cpus 2 --memory 512m`), the mean of two runs. .NET takes three quarters of the container's
limit for the process. There is no result file of these runs.

| Limit | Ingest, µs/span | Flush | Merge | Peak private MB | All 34 reads, ms | B/span |
|---|---|---|---|---|---|---|
| 512 MB | 2.7 | 11.5 | 6.4 | 72 | 3,270 | 57.0 |
| 256 MB | 2.7 | 11.1 | 7.7 | 74 | 3,470 | 57.2 |

## What the answers of this engine leave out

The result files keep its answers as they are. A later engine that answers better will differ in them, and
each difference has to be one of these. For corpus A the right answer was also counted straight off the
spans that were sent; the tool does not do that itself.

- The service graph counts every segment its window touches whole: over the hour it gives about ten times
  the calls of that hour. An edge between two spans in different segments is not there: over all of A, 2
  calls of 145,158 are missing.
- The volume counts a trace once in each segment that holds a part of it: 120,363 traces for 120,361.
- One read of the list by errors or by duration stops after the file in which it has met five times as many
  traces as it was asked for rows, and says so. How many rows that is depends on how the files lie: in A, 168
  of a page of 500 where 1,905 traces have an error, and 68 where 739 are longer than three seconds. The
  stream behind the traces page goes on from there by itself, so nobody misses a row; it takes three reads.
- `p95` in the query language is exact up to 64 values and within 1 % above that.
- Spans of a trace that start in the same nanosecond come in no set order.

## The columnar format (v5), measured 2027-01-01

The old engine at `257d9af4` (format v3) beside the new one at `6e67c404` (format v5, the engine of v1.0.7.192), both
on .NET 11.0.1 and the same machine, with no build and no other test running. Five runs of each over A, B and C and three
over E, in turn; the tables show medians, old → new. The old engine was measured again for this, so its times are not
quite those of the tables above, which were taken on another day; its sizes and answers are the same.

In short: merged files are 2.6 to 2.8 times smaller, and 1.9 to 2.7 times before their merge. The 34 reads together take
a tenth of the time, and what they allocate went from 2.6 GB to 21 MB in A. To take a span in, write it and merge it costs
28 to 58 % less CPU, and the pauses of the collector are a quarter of what they were or less. Taking a span in costs more by
itself, and a trace asked for by its id can take up to 0.3 ms longer.

Corpus E is new: 400,002 spans and 50,416 traces of 28 services over 12 hours, thirteen attributes a span, many of them
long (`--spans 400000 --hours 12 --many-services`). That is about 8 spans a trace, and they come about 50 in an OTLP
request. It has the shape of the files of a server in use and none of their data.

### Size, bytes per span

| Corpus | Files | v3 total | v5 total | Pages of spans | Page indexes | Their figures | Traces by id | Traces by time | Cut traces, and the rest |
|---|---|---|---|---|---|---|---|---|---|
| A, after flush | 284 → 284 | 58.8 | 23.7 | 21.8 | 0.78 | 0.41 | 0.52 | 0.04 | 0.16 |
| A, after merge | 3 → 1 | 56.8 | 21.5 | 20.3 | 0.67 | 0.11 | 0.40 | 0.01 | 0.01 |
| B, after flush | 374 → 374 | 70.6 | 36.9 | 30.6 | 1.83 | 2.36 | 0.73 | 0.37 | 1.03 |
| B, after merge | 6 → 5 | 58.4 | 21.5 | 20.2 | 0.67 | 0.12 | 0.41 | 0.06 | 0.06 |
| C, after flush | 49 → 49 | 58.0 | 21.7 | 20.4 | 0.65 | 0.13 | 0.40 | 0.01 | 0.06 |
| C, after merge | 2 → 1 | 57.2 | 21.6 | 20.4 | 0.65 | 0.09 | 0.39 | <0.01 | 0.01 |
| E, after flush | 139 → 139 | 95.1 | 38.5 | 33.7 | 2.55 | 1.47 | 0.55 | 0.05 | 0.19 |
| E, after merge | 1 → 1 | 88.5 | 31.7 | 28.8 | 1.97 | 0.43 | 0.42 | 0.01 | 0.01 |

The pages of spans are their columns, in merged files 6,800 to 8,500 spans together. The page indexes say which pages may
have a value; their figures are what the statistics and the service graph add up instead of reading spans. The traces by id
and by time are how a trace and a page of the list are found. Cut traces are those with spans in more than one page or file.

Flush and merge wrote 45.3 bytes a span instead of 115 in A, 58.4 instead of 128 in B, 43.2 instead of 115 in C and 70.1
instead of 183 in E, without the log of what waits in memory (below).

### Write path

| Corpus | Phase | CPU µs/span | Clock µs/span | Allocated B/span | gen0/1/2 | GC pause ms | Peak private MB |
|---|---|---|---|---|---|---|---|
| A | ingest | 1.07 → 2.41 | 1.17 → 2.02 | 639 → 332 | 49/34/2 → 24/9/1 | 36.6 → 13.3 | 116 → 57.1 |
| A | flush | 5.98 → 3.99 | 9.54 → 5.02 | 1,442 → 75.8 | 98/91/73 → 4/3/1 | 67.2 → 4.69 | 116 → 57.1 |
| A | merge | 5.59 → 1.50 | 5.60 → 1.53 | 1,174 → 104 | 87/72/6 → 8/6/1 | 136 → 8.73 | 124 → 66.8 |
| B | ingest | 2.40 → 5.67 | 2.60 → 4.07 | 653 → 395 | 14/3/2 → 3/0/0 | 4.83 → 1.25 | 41.7 → 49.5 |
| B | flush | 21.9 → 16.6 | 38.9 → 21.2 | 3,729 → 360 | 137/117/116 → 4/0/0 | 67.5 → 3.11 | 41.7 → 49.5 |
| B | merge | 10.8 → 3.04 | 10.5 → 3.26 | 2,174 → 408 | 29/19/5 → 7/3/1 | 24.6 → 6.46 | 98.9 → 60.9 |
| C | ingest | 2.11 → 2.24 | 1.91 → 1.80 | 636 → 311 | 56/53/11 → 23/22/1 | 385 → 24.0 | 104 → 70.8 |
| C | flush | 4.45 → 2.37 | 5.46 → 2.21 | 530 → 40.5 | 38/38/32 → 4/2/1 | 75.8 → 5.27 | 99.1 → 70.8 |
| C | merge | 4.77 → 0.13 | 4.71 → 0.24 | 828 → 3.80 | 66/38/13 → 0/0/0 | 407 → <0.01 | 169 → 74.2 |
| E | ingest | 2.38 → 4.53 | 2.27 → 3.49 | 727 → 427 | 24/17/2 → 14/10/2 | 15.4 → 16.2 | 94.5 → 56.9 |
| E | flush | 10.4 → 7.97 | 13.4 → 7.75 | 1,586 → 209 | 51/49/41 → 7/4/0 | 34.7 → 6.02 | 94.5 → 56.9 |
| E | merge | 14.1 → 3.67 | 14.2 → 3.71 | 2,099 → 200 | 63/53/5 → 6/6/1 | 90.3 → 10.7 | 116 → 73.6 |

All three together, µs of CPU a span: 12.6 → 7.90 in A, 35.1 → 25.3 in B, 11.3 → 4.73 in C, 26.9 → 16.2 in E. Pauses, ms in
all: 240 → 27, 97 → 11, 868 → 29 and 140 → 33.

The store opens again in 1.7 to 2.5 ms instead of 12.5 to 18.8, and holds 0.2 MB of managed heap at rest.

### Reads

Milliseconds, and kilobytes allocated by one read of corpus A. What was asked is in the table of the old engine above.

| Read | A, ms | B, ms | C, ms | E, ms | A, KB | The same answer |
|---|---|---|---|---|---|---|
| trace, the newest | 0.57 → 0.63 | 0.39 → 0.45 | 0.98 → 0.44 | 2.05 → 0.78 | 74.6 → 5.73 | yes |
| trace, of the middle | 0.54 → 0.37 | 1.01 → 0.49 | 1.61 → 0.56 | 1.44 → 0.63 | 94.1 → 17.9 | no: A, B, C |
| trace, the oldest | 0.23 → 0.36 | 0.23 → 0.46 | 0.24 → 0.50 | 0.40 → 0.60 | 72.2 → 5.70 | yes |
| trace, the longest | 1.12 → 0.49 | 1.59 → 0.58 | 1.30 → 0.66 | 1.88 → 1.11 | 531 → 457 | yes |
| trace, no such | <0.01 → 0.01 | 0.02 → 0.05 | <0.01 → 0.01 | <0.01 → 0.01 | 1.23 → 0.59 | yes |
| ql, everything | 12.3 → 6.01 | 11.6 → 5.28 | 29.2 → 6.70 | 13.8 → 4.63 | 2,551 → 1,719 | yes |
| ql, service | 26.4 → 8.40 | 26.3 → 5.75 | 26.9 → 4.82 | 58.4 → 13.7 | 2,556 → 1,646 | yes |
| ql, errors | 175 → 31.1 | 73.1 → 9.04 | 186 → 27.2 | 171 → 23.9 | 2,600 → 1,551 | yes |
| ql, name | 70.9 → 7.10 | 72.6 → 6.31 | 70.6 → 6.08 | 88.5 → 9.69 | 1,851 → 973 | yes |
| ql, slow roots | 366 → 43.7 | 70.0 → 8.39 | 394 → 43.9 | 171 → 20.5 | 1,084 → 583 | yes |
| ql, HTTP status | 353 → 53.4 | 75.7 → 8.96 | 383 → 53.5 | 178 → 19.2 | 2,795 → 1,623 | yes |
| ql, attribute, common | 36.7 → 6.98 | 32.9 → 5.38 | 38.4 → 4.38 | 85.3 → 10.1 | 2,720 → 1,574 | yes |
| ql, attribute, one trace | 790 → 0.63 | 152 → 0.37 | 869 → 0.66 | 397 → 0.71 | 7,052 → 20.4 | yes |
| ql, attribute, a GUID | 7.36 → 0.80 | 6.47 → 0.38 | 7.43 → 1.34 | 62.2 → 1.08 | 1,360 → 21.2 | yes |
| ql, attribute, no such | 790 → 0.54 | 164 → 0.07 | 848 → 0.29 | 374 → 0.22 | 6,448 → 18.5 | yes |
| ql, number, few | 914 → 64.0 | 181 → 7.18 | 944 → 49.7 | 411 → 42.9 | 12,833 → 319 | yes |
| ql, pattern | 124 → 13.0 | 125 → 12.3 | 127 → 11.9 | 145 → 16.4 | 3,253 → 1,821 | yes |
| ql, or | 241 → 25.9 | 268 → 23.4 | 256 → 27.3 | 419 → 83.3 | 2,365 → 955 | no: A, B, C, E |
| ql, and | 400 → 23.9 | 80.8 → 4.06 | 431 → 25.1 | 182 → 10.3 | 472 → 86.2 | yes |
| list, everything | 16.0 → 2.03 | 2.23 → 2.73 | 34.0 → 0.93 | 74.2 → 2.34 | 9,587 → 1,075 | yes |
| list, service | 14.4 → 4.08 | 1.50 → 2.50 | 27.8 → 2.27 | 66.3 → 8.88 | 9,596 → 1,129 | yes |
| list, errors | 14.1 → 16.9 | 1.34 → 9.68 | 29.7 → 15.1 | 68.4 → 31.3 | 9,535 → 734 | no: A, B, C |
| list, slow | 14.2 → 35.6 | 1.41 → 9.88 | 29.5 → 33.1 | 69.4 → 27.1 | 9,519 → 684 | no: A, B, C |
| window, all of it | 0.05 → 0.01 | 0.12 → 0.03 | 0.04 → 0.01 | 0.02 → 0.07 | 6.99 → 7.77 | yes |
| window, one hour | 4.46 → 3.16 | 2.14 → 0.74 | 2.64 → 0.85 | 5.35 → 2.67 | 5.91 → 7.76 | yes |
| graph, all of it | 0.14 → 0.01 | 0.26 → 0.04 | 0.10 → 0.01 | 0.25 → 0.16 | 37.3 → 9.85 | no: A, C |
| graph, one hour | 4.31 → 3.22 | 2.06 → 0.75 | 2.57 → 0.93 | 5.63 → 2.62 | 19.5 → 9.84 | no: A, B, C, E |
| volume, all of it | 0.32 → 0.30 | 0.51 → 0.62 | 0.05 → 0.02 | 0.14 → 0.12 | 189 → 358 | no: A, C |
| errors by name | 363 → 34.0 | 72.3 → 6.21 | 376 → 33.9 | 175 → 15.0 | 1,700 → 1,676 | yes |
| from spans, count | 1,637 → 93.2 | 275 → 18.8 | 1,750 → 106 | 828 → 40.4 | 919,298 → 313 | yes |
| from spans, by service | 1,658 → 162 | 303 → 35.1 | 1,904 → 176 | 838 → 72.8 | 942,874 → 643 | no: A, B, C, E |
| from spans, by name, one service | 452 → 48.1 | 90.4 → 9.18 | 494 → 48.3 | 197 → 18.4 | 58,458 → 274 | no: A, B, C, E |
| from spans, by attribute | 1,799 → 353 | 341 → 82.6 | 1,870 → 358 | 1,094 → 197 | 582,404 → 768 | no: A, B, C, E |
| from spans, one order | 1,109 → 1.32 | 215 → 1.15 | 1,151 → 1.67 | 512 → 1.44 | 588 → 31.5 | yes |
| **all 34** | **11,398 → 1,044** | **2,651 → 279** | **12,286 → 1,043** | **6,696 → 681** | **2,594,528 → 21,119** | |

### A span in memory, and in the log

Bytes a span, of the first 27,000 of a corpus while they wait for their flush. They do not depend on the machine.

| | In memory, A | In memory, E | In the log, A | In the log, E |
|---|---|---|---|---|
| Old | 620 | 691 | 539 | 609 |
| New | 311 | 383 | 33.1 | 52.7 |

In memory is the managed heap they took, by a full collection before and after. The program that weighed them is not in the
repository: it gives the requests of a corpus to the decoder, the ring and the drainer, as the tool does.

### Two cores and a memory limit

Corpus A whole in a Linux container of two cores (`docker run --cpus 2 --memory 512m`), medians of three runs.

| Limit | Ingest, µs/span | Flush | Merge | GC pauses, ms | Peak private MB | All 34 reads, ms | B/span |
|---|---|---|---|---|---|---|---|
| 512 MB | 1.81 → 2.61 | 6.76 → 3.42 | 5.31 → 1.66 | 257 → 26.0 | 89.0 → 62.0 | 10,930 → 1,122 | 56.8 → 21.5 |
| 256 MB | 1.88 → 2.71 | 7.01 → 3.30 | 6.32 → 1.66 | 311 → 25.0 | 81.0 → 64.0 | 11,871 → 1,129 | 57.0 → 21.5 |

### What is slower, and why

The reasons follow from what is read, and from the rows; no profile was taken.

- **Taking a span in.** By the clock, which is the steadier figure here ([Conditions](#conditions)): 1.17 → 2.02 µs in A,
  2.60 → 4.07 in B, 2.27 → 3.49 in E, and about the same in C. It came with the log that packs: spans that came together are
  packed together before they are written. That takes 0.5 to 1 µs of CPU a span of A by itself, and a tenth of the bytes or
  less. The flush and the merges give back more.
- **A trace by its id:** the newest in A and B by 0.06 ms, the oldest by 0.13 (A), 0.23 (B), 0.26 (C) and 0.20 ms (E). The old
  engine went straight to the rows of the trace. The new one unpacks the columns of their page, thousands of spans of each,
  for the six or eight that are asked for.
- **The list by errors or by duration** reads on until its page of 500 is full. The old engine stopped after the file in
  which it had met five times as many traces as it was asked for. So they give 500 rows in A where they gave 168 and 68,
  and in B 382 and 135, which are all there are, where they gave 73 and 30. By the row they are faster in A, C and E. In B a
  row costs more: 25 µs instead of 18 by errors, and 73 instead of 47 by duration.
- **In B, of small files:** the volume by 0.11 ms in every run, and by the median `list, everything` and `list, service` too, by
  0.5 and 1.0 ms. The old engine had a side file with a row for every trace beside each file, which it read whole: that took
  little where the files are small, and 14 ms or more in A, C and E.

### Answers that differ, and why

The answers of the new engine over the four corpora, 136 of them, were also worked out by a plain walk over the spans that
were sent. None is wrong. Most of what differs is what [the old engine left out](#what-the-answers-of-this-engine-leave-out):

- `trace, of the middle`: spans of a trace that start in the same nanosecond come in a set order now, the longer first.
- `list, errors` and `list, slow`: a page is full while there are rows for it.
- `graph, all of it`: the calls between spans of two files are there. `graph, one hour`: the calls of that hour alone.
- `volume, all of it`: a trace that lies in two files is counted once: 120,361, and not 120,363 or 120,364.
- The three reads `from spans` with a percentile: it is the greatest number of its bucket, which is 1 % wide, and not the one
  that was met first. So it no longer depends on how the spans lie in the files.
- `ql, or`: 206 rows instead of 368 in A. A page of a search ends once it has looked at 100,000 spans. They are looked at by
  whole pages of a file now, and some of those reach hours back, so this page ends nearer to the newest span: 1.5 hours before
  it instead of 2.4. The next page goes on from there, and together they give the same traces.

The result files are in [trace-engine-baseline](trace-engine-baseline), medians as well: `v5-…` for the new engine over the four
corpora, `v3-rerun-…` for the old one measured beside it over A, B and C, and `v3-…` for the old one over E.
`two-cores.json` has every run in a container, and `span-in-memory.json` the spans in memory and in the log.

## Comparing a later engine

Run it over the same corpus file with `--against` one of the result files in
[trace-engine-baseline](trace-engine-baseline), a `v5-…` one: their answers are whole. Sizes and answers do
not depend on the machine. What a read allocates was the same within a few per cent (15 at most) in every
run of the old engine but one, where 12 of the 34 reads had 1.3 to 8 times as much: most likely the shared
pools had let go of their arrays and rented them anew. Times do depend on the machine, so take both engines
on one, in turn, and compare medians, of the allocations too.
