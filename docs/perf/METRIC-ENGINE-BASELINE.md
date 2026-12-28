# Metric engine baseline, before the rework

Measured 2026-12-28 on the engine of `main` at `10d0c960` (file format v3). A later engine is compared with
this: what ingest, flush and rollup cost, what a point weighs, what 26 fixed reads take and answer, and how far
some answers are from a plain recount of the points that were sent.

```
dotnet run -c Release --project tests/Ameto.Perf -- metric-baseline --days 30 --out result.json
… --against earlier.json     also compares the answers, and exits 1 when one differs
```

## In short

- **Peaks are not shown.** `max` without a group-by answers the average of each step: 28.5 % of the true peak over
  an hour, 8.8 % over 30 days.
- **Averages are off where a step spans two files.** Over an hour 53.8 % of the steps are right, over a day 87.6 %.
- **Counters are close:** 98.8 % of the increase over 30 days, more over shorter windows.
- **Reads are quick at this size:** the slowest takes 116 ms. It allocates about 100 MB.
- **It completes in 512 MB and in 256 MB** on two cores, with the same answers.

## Conditions

- Intel Core i7-12700, 20 logical cores, Windows 11, .NET 11.0.1, Release, Workstation GC.
- Five runs, each a process of its own, started after three readings in a row under 15 % of machine load. The
  machine was in ordinary use otherwise. The tables hold the median, figure by figure.
- **Times are rough.** From the fastest run to the slowest, the CPU and time figures above 1 moved by 53 % of the
  median in the middle case and by 181 % at most. Answers and checks were identical in all five runs; the total size moved by less than 0.1 %.
- The corpus is made (seed 42): 2,160 series of 21 metrics from 36 services over 30 days, 23,641,200 points. Only
  the last two days, 6,222,960 points, are in the figures of the phases: a point a minute, a flush every three minutes,
  a rollup pass every five. The older days come at a point every five minutes.
- The store lives on the corpus's clock. `MetricStorageEngine.RollupClockForTest` was added for that; it is null in production.
- Points go in decoded: no HTTP, no OTLP decoding, no JSON. The OS page cache is warm.

## Write path

| Phase | CPU µs/point | Allocated B/point | gen0/1/2 | GC pause ms | Peak private MB |
|---|---|---|---|---|---|
| ingest | 1.12 | 181 | 118/56/20 | 310 | 97 |
| flush | 4.48 | 164 | 70/31/10 | 199 | 97 |
| rollup | 4.28 | 1,273 | 642/284/105 | 1,767 | 97 |

All three are per measured point. 960 flushes, 577 rollup passes, the longest 219 ms. The log held at most
0.5 MB. The store opens again in 393 ms.

## Size

| Tier and kind | Files | Points | MB | B/point |
|---|---|---|---|---|
| 5-minute Counter | 12 | 272,448 | 0.66 | 2.54 |
| 5-minute Gauge | 48 | 338,040 | 2.58 | 8.00 |
| 5-minute Histogram | 10 | 292,860 | 5.79 | 20.73 |
| 1-hour Counter | 47 | 651,600 | 1.67 | 2.69 |
| 1-hour Gauge | 168 | 463,968 | 3.67 | 8.29 |
| 1-hour Histogram | 22 | 364,140 | 10.71 | 30.85 |
| raw Counter | 24 | 71,496 | 0.18 | 2.69 |
| raw Gauge | 144 | 51,300 | 0.47 | 9.63 |
| raw Histogram | 20 | 33,480 | 0.56 | 17.56 |
| all | 495 | 2,539,332 | 26.30 | 10.86 |

These are sizes of made-up points: real label sets and values pack differently.

## Reads

| Read | Rows | ms | Allocated KB |
|---|---|---|---|
| rate by service, 1 h | 36 | 12.2 | 7,621 |
| p95 by service, 1 h | 36 | 12.7 | 9,235 |
| p95, one series, 1 h | 1 | 5.4 | 2,921 |
| counter by service, 1 h | 36 | 6.9 | 6,871 |
| gauge, each, 1 h | 36 | 1.6 | 1,216 |
| heatmap, 1 h | 60 | 11.2 | 9,102 |
| rate by service, 24 h | 36 | 41.2 | 18,959 |
| p95 by service, 24 h | 36 | 58.7 | 36,957 |
| p95, one series, 24 h | 1 | 21.2 | 4,878 |
| counter by service, 24 h | 36 | 17.9 | 17,882 |
| gauge, each, 24 h | 36 | 3.3 | 2,385 |
| heatmap, 24 h | 144 | 60.6 | 35,912 |
| rate by service, 7 d | 36 | 58.6 | 30,824 |
| p95 by service, 7 d | 36 | 91.2 | 61,795 |
| p95, one series, 7 d | 1 | 28.2 | 5,874 |
| counter by service, 7 d | 36 | 30.7 | 24,667 |
| gauge, each, 7 d | 36 | 3.9 | 3,243 |
| heatmap, 7 d | 168 | 82.4 | 62,284 |
| rate by service, 30 d | 36 | 80.5 | 40,609 |
| p95 by service, 30 d | 36 | 109.9 | 102,984 |
| p95, one series, 30 d | 1 | 46.9 | 8,307 |
| counter by service, 30 d | 36 | 49.3 | 37,755 |
| gauge, each, 30 d | 36 | 5.4 | 4,596 |
| heatmap, 30 d | 120 | 116.0 | 101,668 |
| alert, 5 min by service | 36 | 1.2 | 1,002 |
| catalog | 21 | <0.1 | 10 |

Steps: 30 s for an hour, 10 min for 24 h, 1 h for 7 days, 6 h for 30 days. The alert read has none.

## Answers against a recount

| Answered, of what was sent | 1 h by 5 min | 24 h by 10 min | 7 d by 1 h | 30 d by 6 h |
|---|---|---|---|---|
| Gauge maximum, `max` without a group-by | 28.5 % | 19.4 % | 15.7 % | 8.8 % |
| Steps whose average is right | 53.8 % | 87.6 % | 82.3 % | 85.1 % |
| Counter increase | 100.0 % | 99.9 % | 99.9 % | 98.8 % |

- **Maximum.** `max` without a group-by hands each series back as it is, already averaged over the step. In the older
  tiers the peak is gone from the files too. The share depends on how sharp the spikes are: here one sample of 20 times the usual level.
- **Average.** The memory tier and each file are averaged apart, and the merge keeps one of the parts. How many steps
  that touches depends on where the files are cut. A step is counted as right within a millionth. Where the corpus goes from five-minute
  to one-minute points, a plain mean of samples is itself a debatable reference.
- **Counter.** Counted from the last sample of the first step, which is where the engine's first difference starts. What is
  missing is growth before a restart inside a bucket.
- **Stored twice.** 3,168 rolled-up points share series, tier and time with another one: a bucket cut in two by two rollup
  passes. A later merge keeps one of the two.

## Two cores and a memory limit

The same corpus in a Linux container (`docker run --cpus 2`), the mean of two runs each.

| Limit | Ingest µs/point | Flush | Rollup | GC pause in rollup, ms | Peak private MB | All 26 reads, ms |
|---|---|---|---|---|---|---|
| 512 MB | 0.90 | 2.43 | 3.19 | 2,633 | 114 | 1,511 |
| 256 MB | 1.05 | 2.87 | 3.71 | 3,593 | 107 | 1,597 |

The peak is of the three phases, not of the reads. The first two runs at 256 MB ended in an OutOfMemoryException in the
tool's own check for doubled points, after the phases. That check was made smaller and the 256 MB runs repeated; the other runs are from before
that change, which touches neither the phases nor the reads.

## Not measured

A whole server under load, many more series, a store with a backlog of rollups, delta counters, and replicas that share a series.

## Comparing a later engine

Run it with `--against` [the result file](metric-engine-baseline/30d-2160-series.json). An engine that answers better will
differ, and each difference has to be explained by the section on the recount. Take times of both engines on one machine, in turn.
