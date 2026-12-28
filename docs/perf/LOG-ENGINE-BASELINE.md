# Log engine baseline, before the storage rework

Measured 2026-12-17 on `main` at `e96c2e7d` (segment format v7). This is what a new storage format is
compared with: what ingest, flush and merge cost, what the files weigh, and what 24 fixed queries take
and answer. The format that came of it is measured [further down](#the-columnar-format-v8-measured-2026-12-27).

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

## The columnar format (v8), measured 2026-12-27

The old engine at `a6a035e8` (format v7) beside `main` at `c5cff6ed` (format v8, v1.0.7.175), both on
.NET 11.0.1 and the same machine, with nothing else running. Five runs of each, in turn; the tables show
medians, old → new. All 24 answers were equal in every run. Corpus C was not run.

In short: the files are 10 times smaller, a merge needs a third of the memory, and the 24 queries together
take a tenth of the time. Queries the old index answered from its cache in about a millisecond
are slower, by half a millisecond as a rule and by 2.8 ms at most.

### Size, bytes per event

| Corpus | v7 total | v8 total | v8 pages of events | v8 page index | terms | trigrams | grams | ranges |
|---|---|---|---|---|---|---|---|---|
| A, after flush | 292.7 | 27.6 | 19.8 | 7.9 | 3.99 | 1.98 | 1.80 | 0.07 |
| A, after merge | 260.5 | 26.9 | 19.1 | 7.8 | 3.99 | 1.95 | 1.79 | 0.07 |
| B, after flush | 338.7 | 31.4 | 21.3 | 10.1 | 4.13 | 3.64 | 1.88 | 0.11 |
| B, after merge | 283.0 | 26.8 | 19.0 | 7.8 | 3.99 | 1.96 | 1.79 | 0.07 |

The total after a merge is the whole store: in A one small group of files was not due for a merge that day.

### Write path

| Corpus | Phase | CPU µs/event | Allocated B/event | gen0/1/2 | GC pause ms | Peak private MB |
|---|---|---|---|---|---|---|
| A | ingest | 1.09 → 1.16 | 3 → 3 | 0/0/0 → 0/0/0 | 0 → 0 | 173 → 130 |
| A | flush | 3.48 → 2.77 | 76 → 28 | 3/2/2 → 2/2/2 | 6 → 4 | 188 → 143 |
| A | merge | 4.08 → 4.41 | 124 → 10 | 0/0/0 → 0/0/0 | 0 → 0 | 248 → 74 |
| B | ingest | 3.13 → 3.54 | 5 → 7 | 0/0/0 → 0/0/0 | 0 → 0 | 69 → 56 |
| B | flush | 9.32 → 9.90 | 559 → 347 | 12/2/1 → 18/15/14 | 6 → 9 | 78 → 65 |
| B | merge | 5.78 → 6.09 | 336 → 36 | 1/1/1 → 1/1/1 | 0 → 0 | 162 → 54 |

- **Merge, CPU.** 8 % more in A and 5 % more in B, and the runs of the two formats overlap. The
  same five runs on 2026-12-25 had A the other way (4.78 → 4.39) and B 30 % up, so this is no more than
  "about the same, B rather more". Where the difference in B comes from has not been measured. Here every
  file is merged once, and every page is built again. A server merges its files again as they grow, and
  then about half of the pages are moved as they are.
- **Flush of B, gen2.** 14 collections instead of one, 9 ms of pauses in all instead of 6. The cause has not
  been looked for yet.

### Queries

Milliseconds. "First" starts with an empty index cache, "again" with a warm one.

| Query | A first | A again | A allocated MB | A pages opened of 426 | B first | B again |
|---|---|---|---|---|---|---|
| page, no filter | 1.2 → 1.7 | 1.1 → 1.5 | 0.3 → 0.1 | 7 | 1.2 → 1.8 | 1.0 → 1.4 |
| level | 39 → 5.7 | 1.2 → 1.7 | 0.4 → 0.3 | 1 | 20 → 2.0 | 1.3 → 1.3 |
| service | 77 → 4.7 | 1.4 → 2.5 | 0.2 → 0.2 | 8 | 28 → 2.5 | 1.4 → 2.0 |
| level and service | 35 → 4.0 | 1.2 → 1.8 | 0.3 → 0.3 | 3 | 15 → 2.2 | 1.4 → 1.6 |
| template | 33 → 4.1 | 1.2 → 2.1 | 0.5 → 0.2 | 2 | 15 → 1.7 | 1.1 → 1.3 |
| exception type | 37 → 4.1 | 1.3 → 1.8 | 0.5 → 0.3 | 2 | 16 → 2.5 | 1.1 → 1.7 |
| trace id | 40 → 3.7 | <1 → 1.6 | 0.1 → <0.1 | 1 | 18 → 1.6 | <1 → 1.0 |
| id, one event | 58 → 3.8 | 1.0 → 1.6 | 0.1 → <0.1 | 1 | 30 → 1.8 | <1 → 1.1 |
| id, no such value | 36 → 3.4 | <1 → 1.3 | 0.1 → <0.1 | 0 | 21 → 1.5 | <1 → <1 |
| id, in of three | 304 → 5.1 | 300 → 3.3 | 269 → <0.1 | 8 | 88 → 2.3 | 91 → 1.6 |
| id, or of two | 441 → 4.5 | 429 → 2.7 | 287 → <0.1 | 5 | 126 → 2.1 | 117 → 1.5 |
| id, middle of it | 56 → 3.8 | 1.0 → 1.6 | 0.1 → <0.1 | 1 | 16 → 1.9 | <1 → 1.2 |
| words of a message | 50 → 4.1 | 2.4 → 1.9 | 2.8 → 0.2 | 2 | 13 → 2.0 | 1.3 → 1.3 |
| id, end of it | 301 → 42 | 291 → 35 | 250 → 0.1 | 356 | 89 → 11 | 97 → 11 |
| id, as plain text | 45 → 6.4 | 1.2 → 4.0 | 1.3 → <0.1 | 13 | 16 → 2.7 | <1 → 1.4 |
| short list, rare value | 92 → 4.9 | 26 → 2.1 | 23 → 0.2 | 5 | 33 → 2.7 | 9.0 → 2.2 |
| number, 0.1 % of them | 294 → 12 | 304 → 5.7 | 250 → 0.1 | 41 | 91 → 3.3 | 90 → 2.3 |
| number, half of them | 25 → 4.2 | 25 → 1.6 | 39 → 0.2 | 5 | 8.7 → 2.1 | 8.6 → 1.5 |
| count by level | 113 → 60 | 83 → 33 | 0.1 → <0.1 | 0 | 38 → 24 | 23 → 7.7 |
| count by service | 333 → 65 | 315 → 43 | 250 → 0.3 | 426 | 103 → 20 | 93 → 13 |
| count by template | 315 → 50 | 325 → 53 | 250 → 0.4 | 426 | 94 → 15 | 97 → 16 |
| count where id | 52 → 3.8 | 1.0 → 1.4 | 0.1 → <0.1 | 1 | 28 → 1.7 | <1 → 1.0 |
| count where number | 299 → 6.1 | 313 → 3.2 | 250 → <0.1 | 41 | 98 → 2.3 | 87 → 1.5 |
| average by short list | 641 → 68 | 642 → 66 | 283 → 0.3 | 426 | 192 → 24 | 189 → 20 |
| **sum of the 24** | 3,718 → 376 | 3,069 → 274 | | | 1,197 → 136 | 916 → 95 |

Asked of the new format only (A, again): number, the largest 1.2 ms, 3 pages; number, above the largest 1.1 ms, 2 pages; count where exception 9.0 ms, 54 pages; count by exception type 60 ms, 426 pages; id of a failure, as plain text 65 ms, 291 pages.

### What is slower, and why

These are asked again, with the old index in the cache. It knew the very rows. The new index knows pages: a
query asks the filters of the pages, and opens each page that may have a row. On the first ask, with nothing
in the cache, all of them but the page with no filter are 6 to 17 times faster.

Slower in A in each of the five runs, by more than a quarter:

| Query | Again, ms | Pages opened | Why |
|---|---|---|---|
| page, no filter | 1.1 → 1.5 | 7 | the newest 500 events are spread over the files of several levels, and a page of each is opened |
| service | 1.4 → 2.5 | 8 | as above: every page has events of every service, so none is ruled out |
| template | 1.2 → 2.1 | 2 | the filters asked, and two pages. In B, with one page, 1.1 → 1.3 |
| exception type | 1.3 → 1.8 | 2 | the filters asked, and two pages |
| trace id | 0.9 → 1.6 | 1 | the filters of 426 pages asked, and a page opened for one event |
| id, one event | 1.0 → 1.6 | 1 | the same |
| id, no such value | 0.9 → 1.3 | 0 | the filters alone: 0.4 ms for 426 pages. In B, with 129 pages, nothing: 0.8 → 0.8 |
| id, as plain text | 1.2 → 4.0 | 13 | the filters know the pieces of a text and not that they stand together: 12 of the 13 pages had no such event |

"level", "level and service", "id, middle of it" and "count where id" are slower by about half a
millisecond in the median as well, for the same two reasons, but not in each run.

The reasons follow from the pages opened and from the two corpora side by side; no profile was taken.
Asking the filters grows with the number of pages, and opening a page is 0.2 to 0.3 ms; the parts do not add
up exactly. The index is 26 times smaller for it (204 → 7.8 bytes per event in A). No small change that
would win the difference back is known.

"id, end of it" is not among the slower ones (291 → 35 ms), but it opens 356 of 426 pages: the index keeps no
ends of values, and the pieces of a short tail are in most pages.

All queries with their texts, rows and answer hashes, from the third of the five runs:
`v7-net11-loggen-1m.json`, `v8-loggen-1m.json`, `v7-net11-loggen-300k-small-flushes.json` and
`v8-loggen-300k-small-flushes.json` in [log-engine-baseline](log-engine-baseline).

## Comparing a later engine

- Answers must be equal (`--against`). They do not depend on the day, on the flush cadence or on the
  ids an engine assigns: both runs of each corpus, and a run of B with another flush cadence, gave the
  same 24 hashes.
- Sizes and allocations compare directly. Compare CPU and time on the same machine, and re-run this
  baseline there first.
- A change of runtime (.NET 11) needs a run of the old engine on the new runtime, or the runtime's
  effect is counted as the engine's.
