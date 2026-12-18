# Log engine baseline, before the storage rework

Measured 2026-12-17 on `main` at `e96c2e7d` (segment format v7). This is what a new storage format is
compared with: what ingest, flush and merge cost, what the files weigh, and what 24 fixed queries take
and answer.

```
dotnet run -c Release --project tests/Ameto.Perf -- baseline --events 1000000 --out result.json
dotnet run -c Release --project tests/Ameto.Perf -- baseline --corpus <folder of .seg files> --redact --out result.json
… --against earlier.json     also compares the answers, and exits 1 when one differs
```

## Conditions

- Intel Core i7-12700, 20 logical cores, Windows 11, .NET 10, Release, Workstation GC as in the server.
- No other .NET process was running. Every corpus was run twice; the tables show the first run.
- Two runs agreed within 15 % on CPU per event and within 25 % on warm queries longer than 50 ms. Warm
  queries of a few milliseconds and less moved by up to 2x, and first-time readings by up to 1.7x.
- The engine is driven in-process through the CLEF path: no HTTP, no JSON output.

| Corpus | Events | Flush every | Stands for |
|---|---|---|---|
| A | 1,000,000 from `tools/loggen`, seed 42, over one day | 125,000 | a busy server: full tiers |
| B | 300,000 from the same generator | 3,500 | a small server: many small files, then merges |
| C | 183,925 events from an old local data folder, re-ingested | 125,000 | real logs, but a narrow set: 2 levels, about 20 templates, hardly any exceptions or traces |

## Size, bytes per event

| Corpus | Total | Events | Inverted | Trigram | Bloom | Index share |
|---|---|---|---|---|---|---|
| A, after flush | 292.7 | 64.3 | 59.3 | 89.1 | 80.0 | 78 % |
| A, after merge | 260.0 | 55.9 | 57.1 | 87.8 | 59.2 | 79 % |
| B, after flush | 338.7 | 65.3 | 67.0 | 126.3 | 80.0 | 81 % |
| B, after merge | 283.0 | 56.1 | 58.4 | 88.6 | 80.0 | 80 % |
| C (nothing to merge) | 449.8 | 74.5 | 108.6 | 186.7 | 80.0 | 83 % |

"Events" is everything that is not an index section. The bloom filter of a file's first group is sized
before anything is known about its terms; that is the flat 80 bytes.

## Write path

| Corpus | Phase | CPU µs/event | Allocated B/event | gen0/1/2 | Peak private MB |
|---|---|---|---|---|---|
| A | ingest | 1.08 | 3 | 0/0/0 | 172 |
| A | flush | 3.67 | 76 | 3/2/2 | 187 |
| A | merge | 4.61 | 126 | 0/0/0 | 253 |
| B | ingest | 2.97 | 9 | 0/0/0 | 69 |
| B | flush | 8.80 | 566 | 13/2/1 | 78 |
| B | merge | 5.68 | 341 | 2/1/1 | 163 |
| C | ingest | 5.27 | 18 | 1/1/1 | 154 |
| C | flush | 8.16 | 434 | 2/2/2 | 201 |

Flush and merge together are about 90 % of the CPU an event of corpus A costs. Bytes written to disk are
2.1x (A) and 2.2x (B) the final size. GC pauses add up to 7 ms per phase at most.

B and C are short runs and include JIT time, so compare them with themselves and not with A.

## Queries

Milliseconds per query, median. "First" starts with an empty index cache, "again" with a warm one; the
OS page cache is warm in both. A page is 500 rows, newest first.

| Query | A first | A again | A allocated MB | C first | C again |
|---|---|---|---|---|---|
| page, no filter | 1 | 1 | 0.3 | 1 | 1 |
| by level | 54 | 2 | 0.4 | 9 | 1 |
| by service | 87 | 1 | 0.3 | 26 | 1 |
| trace id | 50 | 1 | 0.1 | 12 | <1 |
| id, exact | 58 | 1 | 0.1 | 20 | 1 |
| id, part of it | 59 | 1 | 0.1 | 17 | 1 |
| words of a message | 60 | 3 | 2.8 | 19 | 2 |
| value of a short list | 132 | 32 | 23 | 11 | <1 |
| id `in` of three | 299 | 294 | 269 | 99 | 85 |
| id `or` of two | 438 | 447 | 287 | 135 | 145 |
| `endsWith` | 290 | 311 | 250 | 84 | 91 |
| number, the top 0.1 % | 290 | 287 | 250 | 77 | 85 |
| `count(*) group by @l` | 113 | 97 | 0.4 | 26 | 16 |
| `count(*) group by @service` | 318 | 309 | 250 | 72 | 53 |
| `count(*) group by @mt` | 315 | 344 | 250 | 60 | 61 |
| `avg`, `max` by a short list | 655 | 614 | 283 | 191 | 201 |

What an index answers takes about a millisecond once its index is in the cache and 30–130 ms before that. What no
index answers decodes every row, however few match: about 0.3 µs and 260 bytes a row in A, 0.5 µs and
550 bytes in C.

All 24 queries with their texts, rows and answer hashes are in
[log-engine-baseline](log-engine-baseline): `loggen-1m.json` (A) and `loggen-300k-small-flushes.json` (B).
The result for C stays out of the repository.

## Comparing a later engine

- Answers must be equal (`--against`). They do not depend on the day, on the flush cadence or on the
  ids an engine assigns: both runs of each corpus, and a run of B with another flush cadence, gave the
  same 24 hashes.
- Sizes and allocations compare directly. Compare CPU and time on the same machine, and re-run this
  baseline there first.
- A change of runtime (.NET 11) needs a run of the old engine on the new runtime, or the runtime's
  effect is counted as the engine's.
