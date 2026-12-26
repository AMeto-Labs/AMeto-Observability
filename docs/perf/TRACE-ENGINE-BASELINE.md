# Span engine baseline, before the storage rework

Measured 2026-12-25 on `main` at `0a861eb6` (segment format v3). This is what a new storage of spans is
compared with: what ingest, flush and merge cost, what the files weigh, and what 34 fixed reads take and
answer.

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

## Comparing a later engine

Run it over the same corpus file with `--against` one of the result files in
[trace-engine-baseline](trace-engine-baseline). Sizes and answers do not depend on the machine. What a read
allocates was the same within a few per cent (15 at most) in every run but one, where 12 of the 34 reads had
1.3 to 8 times as much: most likely the shared pools had let go of their arrays and rented them anew. Times
do depend on the machine, so take both engines on one, in turn, and compare medians, of the allocations too.
