# The C# tests and the server in Rust

Every test class of `tests/`, the part of the [plan](PLAN.md) it belongs to, and what becomes of it. A test of the bench reads
`tests/` and fails when a class with tests is not here (`server/bench/tests/every_test_class.rs`).

| State | What it means |
|---|---|
| **to port** | its part is not done until a Rust test holds the same behaviour |
| **bench** | what it checks is seen from outside, and the [bench](BENCH.md) compares it byte by byte; no test of its own is needed |
| **not needed** | it checks something a server in Rust does not have; the reason is beside it |
| **stays C#** | it tests a program that is not rewritten |

A part that ports a class changes its state to **ported** with the path of the Rust test. A class that turns out to check less
than its words say here is no reason to leave it out: the words are a summary, the C# test is the authority.

| Part | to port | bench | not needed | stays C# |
|---|---:|---:|---:|---:|
| 2, Reading | 6 |  | 1 |  |
| 3, Logs | 288 | 14 | 41 |  |
| 4, Metrics | 53 |  | 5 |  |
| 5, Traces | 108 | 1 | 9 |  |
| 6, Sign-in and settings | 30 | 3 |  |  |
| 7, Alerts | 24 | 2 |  |  |
| 8, MCP | 37 | 1 |  |  |
| 9, Replication | 4 |  |  |  |
| 10, Delivery | 7 | 1 |  |  |
| none |  |  |  | 4 |
| **all** | 557 | 22 | 56 | 4 |

## Part 2: Reading

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `EarlierSpanLogTests` | Storage | to port | Span logs of earlier releases are read once, torn or damaged ones too, and left for a way back |
| `FileBoundsConventionTests` | Storage | to port | No reader sizes an allocation from a count in a file without a bound (source scan is C#-only form) |
| `LogIndexCaseFoldTests` | Indexing | to port | Case-fold table and fingerprint agree with the scan's ignore-case and with sections on disk |
| `ManualTimeProviderTests` | Core | not needed | Tests the C# test clock itself, not server code |
| `OldFormatSegmentSourceTests` | Storage | to port | Log segments v4-v7 are read row for row and damaged ones named |
| `PlainSegmentReadbackTests` | Storage | to port | Healthy span segments without attributes read back in full past the bounds checks |
| `SegmentPagedReadTests` | Storage | to port | v8 reads build only wanted rows and refuse damaged or oversized pages |

## Part 3: Logs

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `AggregationColumnsTests` | Query | to port | Aggregations counted off page columns equal those from events, building few rows |
| `AggregationEndpointTests` | Integration | bench | `GET /api/events/aggregate`: measures, groups, nulls, limits, refusals |
| `AggregationEquivalenceTests` | Query | to port | count, sum, min, max, avg and groups equal figures derived from the matching events |
| `AggregationHeaderPathTests` | Query | to port | Header-only count path gives the scan's table and says partial for the right reason |
| `AggregationHonestyTests` | Query | to port | A truncated total is flagged partial; non-numbers contribute nothing |
| `AggregationParserTests` | Query | to port | Aggregation grammar, errors and clause words as property names (parser internals) |
| `AggregationPathProbe` | Perf | to port | count(*) and column groupings build no events: a bound on the work of one query |
| `AggressiveGcGateTests` | Core | not needed | Gate in front of hand-requested gen2 GCs; Rust has no collector to ask |
| `AllocationWindowsTests` | Storage | not needed | Checks the xunit helper that measures GC allocations over several windows |
| `AnyElementTests` | Query | to port | Items[%] any-element semantics on both event roads and through the index (evaluator internals) |
| `AnyStoredValueTests` | Integration | to port | NaN and deep nesting in properties stay readable through WAL replay, flush and merge |
| `AnyValueInEveryFunctionTests` | Query | to port | No property value of any type makes a predicate throw |
| `ApiDocsTests` | Core | to port | docs/API.md keeps stating the ingest failure shapes, including the partial 400 |
| `BackgroundLoopGuardTests` | Storage | to port | Flush, rollup, drain and delete-retry loops survive a failing log line (a panic in Rust) |
| `BlockZoneMapTests` | Storage | to port | Windowed reads skip blocks by min timestamp and lose no event at window edges |
| `BootWalMarkWindowTests` | Storage | to port | A crash at startup never loses the segment-id mark held by the spent WAL |
| `BoundedByteArrayPoolTests` | Core | to port | Total byte cap on parked ingest buffers: a peak memory bound, whatever pool Rust uses |
| `BuildStateProbe` | Perf | to port | Peak memory of one flush and merge stays within the price the engine budgets for it |
| `CaseFoldTierParityTests` | Query | to port | Case folding in the segment index never loses rows the hot tier returns |
| `CatalogScanShutdownTests` | Storage | to port | Shutdown stops and joins the boot segment scan; nothing is opened or renamed afterwards |
| `ChainBalancerTests` | Query | to port | Very long and/or chains compile and evaluate without stack overflow, order kept |
| `ClefAllocProbe` | Perf | not needed | Compares C# allocations of streaming and materialising CLEF readers |
| `ClefBatchScratchTests` | Perf | not needed | Reused scratch must not corrupt earlier events; the borrow checker rules that out |
| `ClefServiceKeyTests` | Core | bench | `@service` and `service.name`, and which of them wins |
| `ClefStreamingParityTests` | Perf | to port | CLEF batch decode: fields and property bytes, truncated prefix kept, garbage rejected, drops counted |
| `ClientPropertyInAHeaderBucketTests` | Query | to port | A client property named like a header bucket is found in segments as in the hot tier |
| `ColdScanFailureLogTests` | Storage | to port | A failed cold scan leaves the store degraded and logs one error about alert rules |
| `ColumnPageOwnerTests` | Storage | to port | A columnar page serves rows of another owner with own columns, properties and sparse reads |
| `ColumnarPageTests` | Storage | to port | A page returns event properties byte for byte for every MessagePack spelling; cut pages are refused |
| `CompiledFilterTests` | Query | to port | Match-all detection and index hints of a compiled filter (internals) |
| `CountsSummaryProbe` | Perf | to port | Month-wide counts come from segment summaries without reading blocks; catalog whole on reopen |
| `DayBucketCompactionProbe` | Perf | to port | Compaction by day and level converges a stand-shaped catalog to few files and loses no event |
| `DespillHalfFlushedBlockTests` | Storage | to port | A despill cut by a crash is redone without writing published level segments twice |
| `DiagnosticsIndexCounterTests` | Integration | to port | Index builder's count of unreadable exception maps reaches /api/diagnostics (row written inside the engine) |
| `DocumentTreeConditionTests` | Query | to port | Every condition the client writes for a node of a document finds the event it came from |
| `DropLogTemplateTruncateTests` | Integration | to port | Template cut to 120 in the oversized-drop warning never splits a surrogate pair |
| `DurableFileTests` | Storage | to port | Durable rename survives power loss, fails retryably and works past MAX_PATH |
| `EventCountsStreamTests` | Integration | to port | Counts stream: progressive frames equal a full read, slots, queueing, budget stop, slow or gone reader |
| `EventExportEndpointTests` | Integration | to port | Export formats and by-id reads, plus concurrent export limit and a slow download holding no search slot |
| `EventGroupsEndpointTests` | Integration | to port | Groups by template with the new-message journal across restart, slots, budget stop, closed store |
| `EventIdGeneratorTests` | Core | to port | Event ids strictly increase, carry the node id, stay unique under concurrent callers |
| `EventIdTests` | Core | to port | Event id layout of time, node and sequence, raw value round trip and ordering |
| `EventTextCutTests` | Core | to port | Over-limit template and exception are cut with the agreed mark, never splitting a character |
| `EventTextLimitTests` | Storage | to port | Message template and exception are cut or refused at their byte limits, and counted |
| `EventsAroundAnAnchorTests` | Integration | bench | Pages before and after an event |
| `EventsOfOtherLimitsTests` | Storage | to port | WAL and spill events over today's text limits are cut on replay and counted once |
| `EventsSearchStreamingTests` | Integration | to port | A sparse search sends found rows before the scan's next pause ends (timing) |
| `ExceptionBytesContractTests` | Core | to port | Byte-level readers of stored @x answer and refuse exactly as the full tree decode does |
| `ExceptionBytesProbe` | Perf | not needed | Measures C# bytes per event on exception paths; no behaviour asserted beyond that |
| `ExceptionDeferredDecodeProbe` | Perf | not needed | Allocation proof that the C# exception tree is decoded lazily |
| `ExceptionExistsFieldTests` | Query | to port | @x.exists spellings resolve to the built-in field and ask the index marker (internals) |
| `ExceptionExistsFilterTests` | Integration | bench | `@x.exists` over files and the write-ahead log |
| `ExceptionFieldUtf8Tests` | Core | to port | One exception field read off bytes gives the same text as the decoded one, over every wire shape |
| `ExceptionIndexFieldsTests` | Indexing | to port | Index reads the three exception fields exactly as the full decode sees them |
| `ExceptionInfoReadTests` | Core | to port | Every exception wire shape decodes alike, split or truncated payloads too; allocation checks drop out |
| `ExceptionOnColumnsOddStoresTests` | Query | to port | Unreadable or very long exception payloads read off columns answer as events do |
| `ExceptionOnColumnsTests` | Query | to port | Filters and groupings on exception fields off columns match the evaluator, building only matches |
| `ExceptionPresenceIndexTests` | Query | to port | has(@x) skips segments without exceptions and returns the same rows after merge |
| `FileSpaceTests` | Storage | to port | Reserving WAL space writes nothing on file systems that cannot reserve |
| `FilterEvalBenchmark` | Perf | not needed | BenchmarkDotNet throughput of the C# evaluator; the bench's load takes its place |
| `FilterEvalProbe` | Perf | not needed | Times FilterEvaluator.Matches in nanoseconds, no behaviour asserted |
| `FilterEvaluatorCompletenessTests` | Query | not needed | Every parser node has an evaluator arm: Rust match exhaustiveness checks it at compile time |
| `FilterEvaluatorTests` | Query | to port | Operators, functions and fields of the filter language against events (evaluator internals) |
| `FilterNestingEndpointTests` | Integration | to port | Ten thousand parentheses, a run of `not`, a rule of fifty thousand clauses: refused or answered, and never the end of the stack |
| `FilterNestingLimitTests` | Query | to port | Nesting past the limit is refused instead of overflowing the stack |
| `FilterParserTests` | Query | to port | Filter text parses to the expected tree, operators and errors (parser internals) |
| `FilterRefusesNonsenseTests` | Query | to port | Typos and unknown operators are refused, never silently reinterpreted (parser internals) |
| `FilterRegexCacheTests` | Query | to port | Compiled pattern cache is held to a memory budget; the .NET automaton checks drop out |
| `FilterRegexTests` | Query | to port | A pattern matches and captures what it says, including the last character |
| `FilterVeilTests` | Query | to port | Deletion by filter hides exactly the matches in range; unfit filters are refused |
| `FirstPageIndexCostProbe` | Perf | to port | First page of an indexed filter costs about what it reads, not what its batch could name |
| `FixtureCleanupTests` | Query | not needed | Test fixture directory cleanup around the .NET SQLite connection pool |
| `FlushCrashSafetyTests` | Storage | to port | A flush killed between level renames loses no event and replays no duplicate |
| `FlushSortSplitProbe` | Perf | not needed | Times the C# sort and level split of a flush |
| `FreeTextFilterTests` | Query | to port | Bare words search template, exception and string properties as the trigram index does |
| `FreeTextOnColumnsTests` | Query | to port | Free text ruled out on page columns returns the evaluator's rows and counts |
| `FreeTextOnColumnsUnderPageIndexTests` | Query | to port | The same free-text answers hold over page-indexed segments (inherited cases) |
| `GroupColumnsTests` | Query | to port | Grouped and sorted tables read off columns equal those from events |
| `GroupIndexBudgetTests` | Storage | to port | An index group is sealed when its index reaches the memory bound, whatever its payload |
| `GroupQueryTests` | Query | to port | first, last, list, filtered aggregates, order and group limits of grouped tables |
| `GzipResponseStreamTests` | Integration | to port | Gzip of event streams: Accept-Encoding rule, a cancelled send leaves a readable stream |
| `HeaderCountEquivalenceTests` | Query | to port | Header-only count equals the full scan, as the alert fast path needs |
| `HeaderOnlyShapeTests` | Query | to port | Only provably level-and-service filters are counted from headers |
| `HealthAndStatsTests` | Integration | bench | `/health`, `/api/stats` |
| `HotHeaderPushdownTests` | Query | to port | Header pre-check on the hot tier never changes the result set or order |
| `HotTierAdmissionTests` | Storage | to port | Spill admission answers exactly as a hot tier would, so a despill never refuses an event |
| `HotTierChunkArrayProbe` | Perf | not needed | Measures managed chunk slot arrays per tier |
| `HotTierCommitTests` | Storage | to port | A hot tier commits memory only for what events reached; a failed commit stores nothing |
| `HotTierExceptionArenaTests` | Storage | to port | Exception bytes are bounded by the tier's payload limit; oversize ones get their own block |
| `HotTierFreezeHandshakeTests` | Storage | to port | Every accepted event is counted at freeze; a write that loses the race is refused |
| `HotTierGeometryTests` | Storage | to port | Hot tier capacity is bounded in native bytes, not just payload or event count |
| `HotTierMaterialiseProbe` | Perf | not needed | Measures C# allocation per materialised hot-tier event |
| `HotTierRowsOwnTheirBytesTests` | Query | to port | Yielded rows own their exception bytes and survive the tier being freed |
| `HotTierScanAllocProbe` | Perf | to port | A hot-tier page or tail poll does work in proportion to the page, not to the tier |
| `HotTierScanTests` | Storage | to port | Sorted hot-tier read equals a full filtered sort for every direction, window, cursor and level |
| `HotTierSegmentTests` | Storage | to port | Hot tier write, capacity, freeze, read order and out-of-order chunk tracking |
| `HotTierSlotArrayRecyclingTests` | Storage | not needed | Pooled template/service slot arrays come back clean: ArrayPool discipline, owned buffers in Rust |
| `HotTierWriteBenchmark` | Perf | not needed | BenchmarkDotNet write throughput of the C# hot tier |
| `IdentifiersTests` | Core | to port | NodeId and SegmentId equality and text form |
| `IndexCountersTests` | Indexing | to port | /api/diagnostics counts overfull index pages and cut property lists |
| `IndexDemandTests` | Query | to port | What an and/or filter requires of the index, as a tree (internals) |
| `IndexGroupPrefilterAllocProbe` | Perf | to port | The per-group prefilter reads far less than the segment: a bound on the work of one query |
| `IndexGroupPrefilterTests` | Query | to port | Per-group prefilter finds whatever a whole-file read finds, in a multi-group segment |
| `IndexHintKeyTests` | Query | to port | Every spelling of a field hints the bucket the builder filed, so no row is lost |
| `IngestAuthBypassTests` | Integration | bench | Ways in without a key, with one that may and one that may not |
| `IngestBodyBufferPoolTests` | Integration | to port | Pooled body buffers: all returned on success, 400, 413, abort and sink fault; memory bound in Rust form |
| `IngestInternShareTests` | Integration | to port | One request adds only its share of texts to the intern pool |
| `IngestInternSourceTests` | Integration | to port | One service filling messages with ids cannot take the intern pool from the others |
| `IngestMalformedBatchReportingTests` | Integration | to port | 400 with ingested and failedAtElement, prefix already stored; also checks the accepted counter inside |
| `IngestPipelineOverheadProbe` | Integration | not needed | A measuring probe of ASP.NET middleware cost per ingest request, no behaviour of its own |
| `IngestResponseBodyTests` | Integration | bench | The bytes of the answer to events that were sent |
| `IngestRouteCorrespondenceTests` | Integration | to port | Which routes skip user auth: every unauthenticated POST is a receiver or named exempt (route table) |
| `IngestSinkFaultTests` | Integration | to port | A fault in the server's sink is 500 and logged, a bad body is 400 with counts |
| `IngestStoreBusyTests` | Integration | to port | Store takes nothing: 503 with Retry-After and counts, drop markers once, waits and abandoned writes |
| `IngestTemplatePoolExhaustionTests` | Integration | to port | Events keep their template once the intern pool is full, before and after flush |
| `IngestTruncatedBodyTests` | Integration | to port | A body the client cut off ingests nothing (declared length, aborted send) |
| `IngestWriteAndSpillTests` | Storage | to port | Engine ingest, swap, flush, spill, despill, replay and shutdown behaviour under faults |
| `IngestionQueryIntegrationTests` | Integration | to port | Events sent and read again; with replication off its addresses lead to the client's page |
| `IngestionTests` | Integration | bench | `POST /api/events`: nothing, one, many, no list, too large |
| `InternPoolRulesProbe` | Perf | not needed | Times intern pool hits and misses; its limits are held by the StringInternPool tests |
| `LargeArrayPoolTests` | Storage | not needed | The .NET large-array pool: sharing and trimming; any Rust buffer cache needs its own bound test |
| `LazyExceptionEvaluationTests` | Query | to port | Exception presence and field predicates answer alike without decoding the whole tree |
| `LazyPrefilterTests` | Query | to port | Indexed page checks only reachable segments and equals the filtered whole |
| `LazySegmentPrimingProbe` | Perf | to port | A small page opens only the segments it needs: a bound on the work of one query |
| `LazySegmentPrimingTests` | Query | to port | Paging over many segments is correct both ways and releases every mapping |
| `LevelOnlyNarrowingTests` | Query | to port | Level-only filters narrow groups by level and return exactly their events |
| `LevelPruneTests` | Query | to port | levels parameter pruning gives the same rows as a full scan |
| `LevelSplitFlushTests` | Storage | to port | A flush writes one sorted segment per level, losing nothing, also on WAL recovery |
| `LevelSplitPooledOrderTests` | Storage | not needed | Count of a pooled, over-long order array travels with it; Rust slices carry their length |
| `LikeAndRegexTests` | Query | to port | LIKE and regex semantics, without exponential or unbounded running time |
| `LikeShapeFastPathTests` | Query | to port | ASCII shortcut for LIKE shapes agrees with the reference matcher |
| `ListByDigitKeyTests` | Query | to port | List read through a digit key is found in segments as by the evaluator |
| `LiveTailFrameProbe` | Perf | not needed | Compares C# allocations of two SSE row writers |
| `LiveTailPollProbe` | Perf | not needed | Measures the fixed C# cost of an empty live-tail poll, asserts nothing |
| `LiveTailPushTests` | Integration | to port | Live tail is woken by writes, keeps reading when a page behind, honours level and filter |
| `LiveTailRowWriterTests` | Integration | to port | Live tail rows coalesce but leave before it parks; budget stop sends rows then one error |
| `LiveTailTests` | Integration | to port | Live tail connects and sends keepalive on an open stream (timing) |
| `LiveTailTimeoutTests` | Integration | to port | A poll past its budget ends the tail with exactly one query-error frame |
| `LogBatchBudgetPinTests` | Integration | to port | Decoded batch memory bound: growth to the limit, mid-decode 503 on CLEF, HTTP, gRPC, released before answer |
| `LogBatchChargeTests` | Integration | to port | Charged bytes of a decoded batch cover what it holds; total held is bounded |
| `LogBatchDecodedBudgetTests` | Integration | to port | Batch weighed before decoding: 413 / RESOURCE_EXHAUSTED, and retry while other batches hold the total |
| `LogBatchDefaultBudgetTests` | Integration | to port | 8 MiB body of empty records refused 413 before decoding on the default limit (memory bound) |
| `LogBatchHeldMemoryTests` | Integration | to port | Per-request limit counts what is actually held, against bodies that expand when decoded |
| `LogBatchScratchTests` | Integration | to port | Parser scratch and intern pool are bounded; oversized records refused before building them |
| `LogCatalogScanFaultTests` | Storage | to port | Boot scan sets aside only segments with bad bytes; busy or newer files are kept and retried |
| `LogDeletionEndpointTests` | Integration | to port | Delete by filter: preview, confirm, hidden at once, rewrite pass, restart, loading store, roles |
| `LogDeletionStoreTests` | Storage | to port | Deletion history and progress are kept in the database across restarts |
| `LogDeletionTests` | Storage | to port | Delete by filter hides events at once and rewrites files without exactly those |
| `LogEventJsonParityTests` | Integration | to port | Golden bytes of an event frame on search, span log lists and live tail |
| `LogFileLookTests` | Storage | to port | A WAL or pool the file system will not open is a failed read, never an empty or deleted log |
| `LogGroupScanTests` | Query | to port | Groups view counts by template equal a reader of every event |
| `LogLevelTests` | Core | to port | Level names parse and print in Seq spelling, unknown falls back to Information |
| `LogMigrationEndToEndTests` | Integration | to port | Old-format segments are rewritten in the background after start and their events found |
| `LogMigrationTurnedOffTests` | Integration | to port | With migration off the old file stays, is not served, diagnostics say why |
| `LogPageJsonProbe` | Perf | not needed | Compares C# allocations of msgpack-to-JSON routes for a page |
| `LogStoreUnavailableTests` | Integration | to port | Closed, loading or degraded log store: 503s and Retry-After, rules left alone |
| `LogVolumeAggregatorTests` | Storage | to port | Counts from headers, hot and cold, equal a full decode by bucket, service and level |
| `LogVolumeScanTests` | Query | to port | Volume chart buckets by time and level equal a reader of every event |
| `LogVolumeTotalsOnlyTests` | Storage | to port | Totals-only counting from catalog counts equals a full decode without opening whole segments |
| `LogVolumeUnreadableSegmentTests` | Storage | to port | Unreadable, merged or deleted segments during a count are reported as partial and warned once |
| `LogWriteBatchLeaseTests` | Storage | not needed | Dispose racing a write returns pooled arrays once; Rust ownership and Drop rule this out |
| `LongTemplateTests` | Storage | to port | Long message templates stay per row, through flush and merge, without extra copies |
| `LongTextCutAtIngestTests` | Integration | to port | Over-long template and exception stored cut with a mark and counted once (also via internal batch) |
| `LongTextCutCountTests` | Integration | to port | Cut counting and log lines with small limits; cut before a string is built; non-UTF-8 |
| `LongTextCutOnEveryRoadTests` | Integration | to port | CLEF, OTLP JSON, protobuf and gRPC all cut a 2 MiB template |
| `LongValueOnBothTiersTests` | Query | to port | A value longer than a text window is found in hot tier and file, opening no other page |
| `MaintenanceCollectShapeTests` | Storage | not needed | Which kind of GC collection a log merge asks for |
| `MemoryBudgetTests` | Storage | to port | Flush, tier, cache and ingest budgets are derived from the host and container memory limits |
| `MergeAbortTests` | Storage | to port | An aborted merge closes its sources and quarantines only batches with bad content |
| `MergeBucketGridSweepTests` | Storage | not needed | Tests the C# test helper for clock anchoring, not server code; Rust tests can inject the time |
| `MergeCompressionProbe` | Perf | to port | Merge compression level gives a smaller file than the flush level at a bounded extra time |
| `MergeCopiesPageIndexTests` | Query | to port | Page filters moved whole by a merge equal those rebuilt from the rows |
| `MergeCopiesReadyPagesTests` | Storage | to port | A merge that moves stored pages writes the same rows, order and counts as a row-by-row merge |
| `MergeCopiesThroughTheEngineTests` | Storage | to port | The engine's merge of merged files moves pages and every row is found through the index |
| `MergeExceptionColumnProbe` | Perf | not needed | C# allocation per exception row in a merge; peak merge memory is held elsewhere |
| `MergeRunPlannerTests` | Storage | to port | Which segments the merge planner picks: size tiers, time order and what a merge may hold |
| `MergeSourcesBudgetTests` | Storage | to port | A merge holds no more source memory than its budget; too-large files are left and said once |
| `MsgPackJsonTranscoderParityTests` | Perf | to port | Exact JSON of stored values: big unsigned, nil in arrays, binary placeholder, nesting |
| `NodeDispatchTests` | Query | not needed | Guards a C# member-hiding trap in the node dispatch tag |
| `NullTestTests` | Query | to port | is null and is not null work in a query instead of becoming word search |
| `OldFormatMigrationTests` | Storage | to port | Background migration of older log segments: order, deletions, limits, crashes and peers |
| `OldFormatSegmentsAtUpgradeTests` | Storage | to port | A start sets older-format segments aside, keeps their ids taken and expires them |
| `OrdinalEqualityTests` | Query | to port | String = and <> stay ignore-case equality, ordering unchanged |
| `OtlpAllocProbe` | Perf | not needed | C# allocations of streaming versus DOM OTLP log parser |
| `OtlpBodyBufferProbe` | Perf | to port | Ingest body buffers are pooled within a memory budget and released under load |
| `OtlpGrpcFramingTests` | Integration | to port | gRPC frame parsing, gzip flag, limits, partial success |
| `OtlpGrpcInflateProbe` | Perf | to port | gRPC inflate buffer is sized from the message, not from the configured ceiling |
| `OtlpGrpcLogBodyTests` | Integration | to port | gRPC log body is given back before waiting for room in the store |
| `OtlpGrpcMessageSegmentTests` | Integration | to port | Uncompressed gRPC message read at its offset for logs, traces, metrics |
| `OtlpGzipTests` | Integration | to port | Gzip inflate: truncated, trailing bytes, bombs, limit, out of memory |
| `OtlpHttpGzipTests` | Integration | to port | Gzip OTLP on six paths: ingest, 413/415/400, memory cost of bombs, throttled warning |
| `OtlpHttpOversizedBodyStatusTests` | Integration | to port | 413 for a body over the limit that comes in chunks, with no length said first |
| `OtlpInflateGateTests` | Integration | to port | Only N gzip bodies inflated at once: waiting, cancellation, 503, slots never leaked |
| `OtlpJsonFuzzTests` | Integration | to port | Generated JSON bodies: property map size counted exactly and reads back |
| `OtlpJsonMemberOrderTests` | Perf | to port | OTLP/JSON reads the same whatever order object members come in, logs and traces |
| `OtlpJsonResourceOrderTests` | Integration | to port | Resource written after scopeLogs still applies; severityText read as in protobuf |
| `OtlpJsonRoomTests` | Integration | to port | JSON log parser's held memory and stored text: limits, escapes, non-UTF-8 |
| `OtlpLogJsonValueTests` | Integration | to port | Values in JSON log bodies stored as trace values are |
| `OtlpLogProtoInvalidUtf8Tests` | Perf | to port | Invalid UTF-8 in protobuf log strings is stored with U+FFFD replacements |
| `OtlpLogProtoLimitsTests` | Perf | to port | Hostile nesting, overrun lengths and truncated protobuf log uploads are refused safely |
| `OtlpLogProtoParityTests` | Perf | to port | Protobuf logs map to exact timestamp, level, template, ids and property bytes |
| `OtlpLogProtoProbe` | Perf | not needed | Allocation and time of span parser versus DOM for protobuf logs |
| `OtlpLogServiceTests` | Perf | to port | service.name of the resource becomes @service once; non-string or empty stays a property |
| `OtlpLogTemplateAttributeTests` | Integration | bench | `{OriginalFormat}` becomes the template |
| `OtlpLogTemplateAttributeTests` | Perf | to port | {OriginalFormat} becomes the event template, the body kept where it cannot be rendered back |
| `OtlpMalformedBatchNotifyTests` | Perf | to port | A batch failing midway still wakes the drainer for its accepted prefix |
| `OtlpOutOfMemoryTests` | Integration | to port | Out of memory while ingesting is 503/UNAVAILABLE to retry, never 500 or 400 |
| `OtlpOversizedBodyTests` | Integration | to port | Body buffer never grows past the ceiling before refusal |
| `OtlpProtoDecoderTests` | Integration | to port | OTLP protobuf decoding of nested messages and unknown fields, all three signals |
| `OtlpResponseWriterProbe` | Perf | bench | The bytes of the answers of OTLP |
| `OtlpStreamingParityTests` | Perf | to port | OTLP/JSON logs decode to the exact stored bytes, escaped values included |
| `OversizedDropMarkerTests` | Integration | bench | What stands in the place of a property over its limit |
| `OversizedRawDropLogTests` | Integration | to port | Oversized OTLP record drop is logged with the producer, once a second, counted once |
| `OwnerAsyncTests` | Core | not needed | .NET async state machine surviving OutOfMemoryException; no counterpart in Rust |
| `PageFilterTests` | Query | to port | Rows ruled out on page columns: answers equal full evaluation, few rows built |
| `PageIndexAbsentPropertyTests` | Query | to port | A group none of whose rows has the property is not read, and no row is lost |
| `PageIndexChecksTests` | Indexing | to port | A verified index section is trusted only for the same bytes, group and file, for a while |
| `PageIndexCutListsTests` | Query | to port | A cut-short property list never denies what it left out |
| `PageIndexDamagedPropertiesTests` | Indexing | to port | A row with damaged properties is indexed as far as it reads and never fails the flush |
| `PageIndexEntriesTests` | Indexing | to port | A zero hash is held, counted and written into the page filter like any other |
| `PageIndexExceptionTests` | Indexing | to port | The exception marker names every row the scan counts as having an exception |
| `PageIndexLargeTextTests` | Indexing | to port | Text longer than a window indexes as if whole while builder scratch stays one window |
| `PageIndexListByKeyTests` | Query | to port | List read through a key beside a map is returned from segments as from hot tier |
| `PageIndexOverfullPageTests` | Indexing | to port | Overfull page keeps a bounded filter and is never denied a row it holds |
| `PageIndexQueryTests` | Query | to port | Queries over page-indexed segments equal the evaluator and open only needed pages |
| `PageIndexQuestionTreeTests` | Indexing | to port | And/or/list questions to the page index prune pages without losing a match |
| `PageIndexRangeTests` | Indexing | to port | Numeric ranges per page: orderings skip only pages that cannot hold a match |
| `PageIndexShallowQueryTests` | Query | to port | Segments written with flatten depth zero lose no rows when read at default depth |
| `PageIndexTests` | Indexing | to port | Page index never rules out a page holding the asked value; unreadable sections are not used |
| `PageNarrowedAnswersTests` | Query | to port | Index-narrowed reads equal a scan through levels, direction and cursors |
| `PercentilesTests` | Query | to port | p50-p99 exact for few numbers, bounded error for many, order-independent |
| `PerfSmokeTests` | Perf | not needed | Throughput smoke test of C# primitives; bench load and ported unit tests cover them |
| `PoolTrimPolicyTests` | Core | to port | Parked buffers are released only under real memory pressure, with an interval and a size floor |
| `PreparedFilterTests` | Query | to port | A prepared tail filter is used only when compiled from the request's own text |
| `PropertiesWordTests` | Query | to port | @Properties['name'] reads the same path as the bare name, unreachable names refused |
| `PropertyProbeTests` | Query | to port | A predicate reads one property, same answers as the map, without building it |
| `QueryDeadlineTests` | Integration | to port | Per-poll budget of the live tail and cancel by client leaving |
| `QueryDocsTests` | Query | to port | Every example in docs/FILTER_EXPRESSIONS.md parses (parser test) |
| `QueryEndpointTests` | Integration | to port | `GET /api/query` over events and spans, refusals, scopes; an answer too large for one piece arrives whole |
| `QueryFieldSampleTests` | Integration | to port | Field names offered by the Query page read back; samples bounded (unit) |
| `QueryGuardTests` | Integration | to port | Search slots are never lost on failed or cancelled waits; counts take half |
| `QueryTests` | Integration | bench | `GET /api/events`: filter, count, direction, cursor |
| `QueryValidationTests` | Integration | bench | Refusals of every endpoint that takes a filter or a window |
| `QueryWindowPinTests` | Query | to port | A merge or retention during a query costs no row and leaks no pin or reader |
| `QueryWithoutTracingTests` | Integration | to port | With tracing off a query of events works and one of spans is refused |
| `ReceiverFirstSuspensionTests` | Integration | not needed | .NET async state-machine boxing failing at first await; slot and buffer leaks are held by gate tests |
| `ReceiverFramesAboveTests` | Integration | not needed | .NET-only: failure in Kestrel frames above a handler reusing HttpContext |
| `ReceiverWaitOutTests` | Integration | to port | A receiver never blocks its thread to wait; answers from what the write did, loses no gate slot |
| `RegexOutOfTimeEndpointTests` | Integration | to port | Regex out of time marks every answer as partial and refuses deletion (needs a forced clock) |
| `RegexOutOfTimeTests` | Query | to port | A timed-out pattern leaves the event undecided and marks the answer partial |
| `RetentionMathTests` | Core | to port | Retention of centuries saturates and never deletes everything; day counts are bounded |
| `RetentionPolicyTests` | Core | to port | Per-level default TTL, fallback and segment expiry |
| `RetentionStoreBoundsTests` | Storage | to port | Retention days are refused or clamped to bounds so cutoffs cannot overflow |
| `RetentionStoreFileLifetimeTests` | Storage | to port | The retention store holds no handle on Ameto.db between calls |
| `RowPlaceTests` | Query | to port | Total order of rows by time, events before spans, decides first, last and ties |
| `ScanPaceTests` | Query | to port | A row found early is on the wire before a long synchronous scan ends |
| `SegmentBlockBufferGrowthTests` | Storage | not needed | A failed grow must not leave a returned buffer in ArrayPool; ruled out by ownership in Rust |
| `SegmentBlockGeometryTests` | Storage | to port | Fixed per-row cost used to cut pages, groups and report uncompressed bytes |
| `SegmentBucketAdversarialProbe` | Storage | to port | Compaction converges and write amplification stays bounded for stragglers and overlaps |
| `SegmentBucketCompactionTests` | Storage | to port | Merging settles at one segment per time bucket and level, bounded by the level's TTL |
| `SegmentCatalogKeyTests` | Storage | to port | Segments are keyed by node and id, so peer segments never evict local ones |
| `SegmentCatalogSwapTests` | Storage | to port | A merge swaps sources for output in one catalog step that no reader sees half done |
| `SegmentCountsEngineTests` | Storage | to port | Count summaries answer like the scan, are backfilled and survive damage |
| `SegmentCountsStoreTests` | Storage | to port | counts.db rows are tied to their file; a bad database is set aside |
| `SegmentCountsSummaryTests` | Storage | to port | A segment's counts section matches its events exactly or is refused |
| `SegmentDeleteRetryTests` | Storage | to port | A segment a reader holds open is deleted later and never resurrected by a restart |
| `SegmentExceptionColumnTests` | Storage | to port | Exception bytes are stored in the column exactly as the client sent them |
| `SegmentGoldenFormatTests` | Storage | to port | A golden hash pins the bytes of a written log segment |
| `SegmentGroupReadTests` | Query | to port | Reading a segment group by group equals reading the file, early stop asks no further |
| `SegmentIdAcrossRestartTests` | Storage | to port | Segment ids are never reused after restarts, clean or crashed |
| `SegmentIdAllocatorTests` | Storage | to port | Concurrent reservations and imports never reuse a segment id |
| `SegmentIndexGroupTests` | Storage | to port | Multi-group segments keep every event and the group directory partitions the file |
| `SegmentMergeTests` | Storage | to port | Small-segment merge keeps events byte for byte, quarantines bad files and recovers manifests |
| `SegmentOpenCountTests` | Query | to port | A query maps each segment once and releases every mapping |
| `SegmentReaderLazyDecodeTests` | Storage | to port | Exceptions are decoded only when asked and repeated templates share one string |
| `SegmentSortOrderTests` | Storage | to port | Segment row order is timestamp then id regardless of arrival, and splits by level exactly |
| `SegmentWriterAllocProbe` | Perf | to port | Writing a segment uses scratch of one block, not memory growing with the tier |
| `SelectExecutorTests` | Query | to port | from/select table: values, order, limits and what it says when rows are missing |
| `SelectFieldReaderTests` | Query | to port | Values read off bytes equal the materialised ones, over malformed maps too |
| `SelectQueryParserTests` | Query | to port | from, select list and order by parse or explain their error (parser internals) |
| `ServerIndexWiringTests` | Query | to port | The server's segments get the page index at the configured depth with counters wired |
| `ServiceFieldSpellingTests` | Query | to port | All spellings of @service resolve to the header field in evaluator and index |
| `ServiceInternProbe` | Perf | to port | service.name is interned once per resource block, not per record: work bound on ingest |
| `ServicePastFullPoolTests` | Integration | to port | Events keep @service once the intern pool is full |
| `ServiceTermRulingTests` | Storage | to port | Rules for which events and files a per-service retention term removes |
| `ServiceTermVeilTests` | Query | to port | Events past a service's retention term vanish from search, groups and charts at once |
| `ServiceTermsEndpointTests` | Integration | to port | /api/retention/services table validation and roles; also checks the terms in force in the engine |
| `ServiceTermsEndpointUnreadableTests` | Integration | to port | Unreadable terms table at start: page told, stale save refused |
| `ServiceTermsEndpointVeilTests` | Integration | to port | Events past their service's term are hidden at once though the file holds them (clock-relative) |
| `ServiceTermsStoreTests` | Storage | to port | Per-service retention terms persist; a wrong cell never shortens a term |
| `ServiceTermsTests` | Storage | to port | Retention by service term rewrites files without expired events, safe across stops |
| `ShutdownLoopJoinTests` | Storage | not needed | A .NET await that cannot be registered for lack of memory during teardown |
| `ShutdownWaitThatFailsTests` | Storage | not needed | Teardown waits failing to set up on out of memory; Rust aborts instead of throwing |
| `SseJsonWriterBatchingTests` | Core | to port | SSE rows coalesce into few sends, a lone row is not held, none lost or sent twice |
| `SseJsonWriterEncodingTests` | Core | bench | The frames of a stream and the escapes in them |
| `SseJsonWriterPositionTests` | Core | to port | Live tail's resume position moves for accepted rows only, so no row is repeated or skipped |
| `SseJsonWriterSourceTests` | Core | to port | Rows found so far are sent whenever the scan waits; send failures surface as themselves |
| `StorageEngineBudgetWiringTests` | Storage | to port | The engine enforces the derived budgets: tier slots, flush width and merge share |
| `StorageEngineShutdownTests` | Storage | to port | Shutdown waits for writes, flushes and readers before freeing tiers |
| `StorageLimitStoreTests` | Storage | to port | Storage limit and its removals persist; a bad stored limit is off |
| `StorageLimitTests` | Storage | to port | Storage limit removes oldest files to a size or free space, never the last day |
| `StoredValueJsonTests` | Core | to port | Every value an event may hold is written as JSON, none makes the whole list an error |
| `StreamingMergeCrashSafetyTests` | Storage | to port | A merge interrupted at any step leaves each event once, via its manifest |
| `StreamingMergeMemoryProbe` | Perf | to port | Peak merge memory stays flat as the merged segment grows |
| `StreamingMergeOrderTests` | Storage | to port | Equal timestamps merge in id order, keeping duplicates and index access |
| `StringInternPoolBenchmark` | Perf | not needed | BenchmarkDotNet throughput of the C# intern pool |
| `StringInternPoolClaimTests` | Core | not needed | Pool state after OutOfMemoryException inside ConcurrentDictionary growth; Rust aborts on OOM |
| `StringInternPoolForceInternTests` | Core | to port | WAL recovery restores pool indices of several processes without mapping one index to another text |
| `StringInternPoolShareTests` | Core | to port | One request may add only a fixed share of the intern pool |
| `StringInternPoolSlotArrayTests` | Storage | to port | Pool growth under readers and the id cap under concurrent misses |
| `StringInternPoolSourceTests` | Core | to port | One noisy service cannot fill the intern pool for the others |
| `StringInternPoolTests` | Storage | to port | Interning gives stable indices and one instance under concurrency |
| `StringSpellingATypedTermTests` | Query | to port | A string spelling a typed value's index form is not lost across flush and merge |
| `SubqueryTests` | Query | to port | in (select …) over hot and cold: limits, partial and size caps |
| `TemplateJournalTests` | Storage | to port | First-seen time of message templates, its cap and its file |
| `TemplateRetentionProbe` | Perf | to port | Hot tier keeps one copy of a repeated template, not one per event: memory bound |
| `TestDataDirectoryTests` | Storage | not needed | Tests the xunit teardown helper that deletes temp directories |
| `TextSightsTests` | Core | to port | Texts turned away once are recognised at their second sight within bounded slots and time |
| `TierMergeOrderTests` | Query | to port | Hot and cold merge in one global order with keyset paging reaching each event once |
| `TimeBoundsTests` | Query | to port | @t comparisons give exact scan bounds and chronological matches |
| `TraceIdFilterDispatchTests` | Query | to port | @tr and @sp equality finds rows in hot and cold as the string compare did |
| `TrigramOrHintTests` | Query | to port | OR branches give no trigram hints, so cold segments lose no rows |
| `UnboxedPropertyTextTests` | Query | to port | Text predicates on raw msgpack agree with the map, duplicates and types included |
| `UnfiledValueHintTests` | Query | to port | Empty and unfiled values give no index hint, so flushed rows are not lost |
| `Utf8StringComparerTests` | Storage | not needed | Comparer matching UTF-8 bytes to .NET UTF-16 strings in a dictionary |
| `Utf8StringTableTests` | Storage | to port | The shared template/service table is bounded by entries and text, bad UTF-8 included |
| `ValueFormsAcrossTheFlushTests` | Query | to port | Same rows before and after flush for big integers, doubles, arrays and nesting |
| `ValueFormsCoverTheScanTests` | Query | to port | Every value-literal pair the scan matches is found by the index, on any culture |
| `ValueTestTests` | Query | to port | Predicate on a bare value answers as the evaluator does on an event |
| `WalFlushTickProbe` | Perf | to port | WAL flush tick syncs only dirtied ranges and an idle tick does no I/O |
| `WalFlushTickTests` | Storage | to port | WAL flush tick writes only new bytes, never blocks appends and retries failures |
| `WalFromALaterReleaseTests` | Storage | to port | A WAL of a later format is kept with its id block, not deleted |
| `WalRecoveredServiceTests` | Storage | to port | Replay restores each event's service and template, never another WAL's |
| `WalReservationTests` | Storage | to port | Both WALs reserve their disk blocks at open and growth; a failed open changes nothing |
| `WalSegmentIdTests` | Storage | to port | Merges never take an id from the live WAL's block |
| `WalServiceProbe` | Perf | not needed | Measures append cost of carrying the service; the WAL v5 layout itself is held by format tests |
| `WalServiceRecoveryTests` | Integration | to port | Service name kept through a crash replay for CLEF and OTLP; long service cut once |
| `WalUnpooledTemplateTests` | Storage | to port | Templates outside the pool survive WAL replay |
| `WalWriterPathTests` | Storage | to port | WAL appends are not stalled by fsync or growth |
| `WalkIndexesWhatTheScanReadsTests` | Query | to port | The index walk files every property shape the way the scan reads it |
| `WindowAtTheEdgeOfTheCalendarTests` | Integration | to port | Window ending on year 1 answers on six endpoints; live tail filter reuse unless it compares @t |
| `WorkingSetTrimmerProbeTests` | Storage | to port | Freed memory is returned to the OS where possible; statm parsing. .NET exception checks drop |
| `WriteAheadLogTests` | Storage | to port | Log WAL append and recovery: exceptions, services, trace context, torn and garbage tails |

## Part 4: Metrics

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `BudgetStartupLineTests` | Storage | to port | Metric and trace engines print the budgets they actually enforce at startup |
| `MemoryShedRegistryTests` | Core | to port | Under RAM pressure every registered holder is asked to shed, one failure not stopping the rest |
| `MetricAggregatorGoldenTests` | Storage | to port | Aggregation, quantile and merge results pinned on seeded data |
| `MetricBudgetWiringTests` | Storage | to port | Metric tier, exemplar ring, series and WAL ceilings derived from host memory and options |
| `MetricCatalogNamesTests` | Storage | to port | Metric name list matches hot and cold data without walking every series |
| `MetricCatalogRepeatedKeyTests` | Storage | to port | The label catalog offers only the value a filter would match for a repeated key |
| `MetricCatalogSeedTests` | Storage | to port | Catalog seeded from cold files equals one built by a full decode, torn files included |
| `MetricChunkedRewriteTests` | Storage | to port | Compaction in series chunks is lossless and honours the series cap per file |
| `MetricColdScanFaultTests` | Storage | to port | Startup deletes a metric file only for bad bytes; busy, missing or newer files are kept |
| `MetricDownsampleGoldenTests` | Storage | to port | Downsample and rollup values and the bytes they write, including NaN and ties |
| `MetricDownsampleNonFiniteTests` | Storage | to port | Stepped reads and rollups skip non-finite samples |
| `MetricExemplarIngestProbe` | Storage | not needed | Prints exemplar cost per item and checks a pooled handover array is cleared |
| `MetricExemplarRingTests` | Storage | to port | Exemplar ring keeps the newest entries under concurrent adds and reads without copying it |
| `MetricFlushAllocProbe` | Storage | to port | Hot tier stays within its byte budget and a flush writes compact files |
| `MetricFormatV3Tests` | Storage | to port | Metric file v3 round-trip, splitting and naming; v2 files stay readable |
| `MetricHotQueryIndexTests` | Storage | to port | Hot queries read only their metric and answer time ranges sorted, out-of-order series included |
| `MetricHotTierRetentionProbe` | Storage | to port | An idle or drained tier releases series memory; failed writes restore every point |
| `MetricIngestBatchTests` | Storage | to port | A batch is logged once and published only if the WAL took all of it |
| `MetricIngestContentionProbe` | Perf | not needed | Lock contention timing with no assertion; the bench's load takes its place |
| `MetricLabelInterningTests` | Storage | to port | Label sets compare by value and interning past its cap still returns the right text |
| `MetricLabelLookupTests` | Storage | to port | Looking up label text adds nothing to the pool and decodes bad UTF-8 as interning does |
| `MetricLabelMatcherTests` | Storage | to port | Label filter matching: exact value, '\|' options, empty and absent keys |
| `MetricLabelPoolChurnProbe` | Perf | to port | Metric label pool under pod churn: cap, one reset per interval, live series keep their labels |
| `MetricLabelPoolResetTests` | Storage | to port | A full label pool is reset by interval and a series stays one series across it |
| `MetricMergeWindowTests` | Storage | to port | A merge takes only files lying wholly inside its tier's time window |
| `MetricPointFieldsTests` | Storage | to port | Queries that need no histogram buckets get the same answer without reading them |
| `MetricQueryAllocProbe` | Storage | to port | A cold query costs memory by points returned and answers the latest over several segments |
| `MetricQueryGoldenTests` | Storage | to port | Cold and hot query answers pinned, repeated label keys included |
| `MetricReaderInterningTests` | Storage | to port | A cold read reuses interned label text and adds none to the pool |
| `MetricReaderPoolTests` | Storage | to port | Large blocks are freed after a read and the compressed one before series are walked |
| `MetricReaderRangeTests` | Storage | to port | Range filtering during decode keeps inherited histogram buckets and skips other points |
| `MetricReaderStreamingProbe` | Storage | to port | Series are read as a stream, holding far less than the whole file |
| `MetricResponseShapeTests` | Integration | to port | The bytes of every answer about metrics; NaN and a label named twice past the first flush of a large one |
| `MetricRewriteBackoffTests` | Storage | to port | Failing rewrites back off, bad sources are left out and own outputs are not re-merged |
| `MetricRewriteBudgetTests` | Storage | to port | Rewrites are bounded by bytes, clipped at retention and take turns with trace merges |
| `MetricRewriteChunkTests` | Storage | to port | Chunked rewrite leaves no output on a bad or vanished source and keeps last series bounds |
| `MetricRewriteProbe` | Storage | to port | Chunked rewrite memory is bounded by its output; the .NET pool asserts drop out |
| `MetricRewriteUnderStandLimitsTests` | Storage | to port | Compaction and rollup of heavy histograms finish inside a small memory limit |
| `MetricRollupCollectShapeTests` | Storage | not needed | Which kind of GC collection a metric rollup asks for |
| `MetricSeriesJsonTests` | Storage | to port | Series JSON bytes: labels, repeated keys and non-finite values as null |
| `MetricShutdownSeamTests` | Storage | to port | Queries survive a dispose, later reads answer empty and retention stops |
| `MetricStoreStatsTests` | Storage | to port | Arithmetic of /api/metrics/stats: bytes by time bucket, totals and top ten metrics |
| `MetricStoreUnavailableTests` | Integration | to port | Closed or loading metric store: 503, rules unchanged, degraded setting |
| `MetricStoredRepeatedKeyTests` | Integration | to port | Stored series with a repeated label key match the last value in filters and in a metric rule |
| `MetricWalAppendContentionProbe` | Storage | not needed | Prints metric WAL append cost per thread; asserts nothing |
| `MetricWalGrowthProbe` | Storage | to port | Appends that fit do not wait for another thread's WAL growth |
| `MetricWalTests` | Storage | to port | Metric WAL append, replay, commit generations, torn tails and series pool |
| `MetricWalV2Tests` | Storage | to port | Metric WAL v2 checksums stop replay at torn entries and v1 logs are upgraded |
| `MetricWriterBlockCapTests` | Storage | to port | The writer never produces a block larger than the reader will open |
| `MetricWriterBytesGoldenTests` | Storage | to port | Bytes of metric files pinned for small and multi-metric shapes |
| `OtlpMetricLabelCapTests` | Perf | to port | A data point or resource past the label cap is refused, others kept, both encodings alike |
| `OtlpMetricLabelInternTests` | Perf | to port | Repeated series decode to shared labels; past interner bounds every point still arrives whole |
| `OtlpMetricPointBudgetTests` | Integration | to port | Metric batch weighed before decoding: 413 / RESOURCE_EXHAUSTED, counts match parser, throttled warning |
| `OtlpMetricProtoParityTests` | Perf | to port | Protobuf metrics map to exact items: edge cases, attribute types, exemplars, repeated keys |
| `OtlpMetricProtoProbe` | Perf | not needed | Allocation and time of span parser versus DOM for protobuf metrics |
| `PackedPointsTests` | Storage | to port | Packed points between flushes read back bit for bit, in order and small |
| `SeriesHashesTests` | Storage | to port | The series-counting hash set is capped, thread-safe and a few bytes per series |
| `StringInternPoolExhaustedProbe` | Perf | to port | A full label pool answers concurrent misses correctly and warns only once |

## Part 5: Traces

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `AmetoIngestEndpointsTests` | Integration | to port | Recognises the server's own OTLP receiver URLs (with base path) so exporters' spans do not loop |
| `CaseFoldTests` | Storage | to port | Span file index and filter fold letter case with the same .NET table; a foreign table answers in full |
| `DurationBoundTests` | Storage | to port | minDurationMs/maxDurationMs are read exactly as nanoseconds or refused with a reason |
| `HistogramBucketsAllocTests` | Storage | to port | Duration bucket bounds and percentile lookup; the zero-allocation assert is .NET-only |
| `HugePageOptOutDecisionTests` | Perf | to port | Reading of the Linux madvise result for the span arena, if the Rust arena advises the same |
| `OtlpGrpcTraceSinkTests` | Perf | to port | gRPC trace export stores the same spans and reports refused suffix, busy and empty batches alike |
| `OtlpTraceAllocProbe` | Perf | not needed | C# allocations of streaming versus DOM OTLP trace parser |
| `OtlpTraceJsonSurrogateTests` | Perf | to port | A lone surrogate escape in OTLP/JSON traces is stored as U+FFFD, not refused |
| `OtlpTraceJsonValueTests` | Integration | to port | JSON trace attribute values stay one value each in the stored map |
| `OtlpTraceMoreTests` | Perf | to port | Span status text, events and links are read alike from protobuf and JSON |
| `OtlpTraceProtoInvalidUtf8Tests` | Perf | to port | Invalid UTF-8 in protobuf span strings is stored with U+FFFD replacements |
| `OtlpTraceProtoLimitsTests` | Perf | to port | Trace parser edges: nesting depth, truncation, overrun lengths, escaped strings |
| `OtlpTraceProtoParityTests` | Perf | to port | Protobuf spans: every field, drop rules and attribute blob byte for byte |
| `OtlpTraceProtoProbe` | Perf | not needed | Allocation of span parser and of a debug log line when debug is off |
| `OtlpTraceRouteParityTests` | Perf | to port | JSON and protobuf trace parsers agree on one payload, status and attribute lengths included |
| `OtlpTraceStreamingParityTests` | Perf | to port | OTLP/JSON spans: fields, attribute bytes, drop of bad ids and self-targeting client spans |
| `QueryReadsTests` | Query | to port | A query names the span fields and attributes it looks at |
| `ServiceGraphTests` | Storage | to port | Service map p95 is the same over hot, filed and cut spans |
| `SharedAttributeWalkTests` | Storage | to port | One walk of a span's attributes answers every predicate as separate walks would |
| `SlabArenaCommitTests` | Perf | to port | Span arena commits memory only up to its high-water mark, safe under concurrency |
| `SpanAggregationTests` | Integration | to port | TraceQL span grouping from attribute bytes, limits (unit over engine) |
| `SpanAttributeRoundTripTests` | Storage | to port | Every OTLP attribute value type comes back to the byte after file and merge |
| `SpanColumnFilterTests` | Storage | to port | Filtering on page columns selects exactly what the span evaluator selects |
| `SpanCultureTests` | Storage | to port | Numbers are matched and stored as invariant text, as .NET wrote them |
| `SpanDemandTests` | Query | to port | What a filter lets the span store skip never excludes a matching span |
| `SpanDrainerFinalDrainTests` | Storage | to port | Shutdown drains every published span even while the drainer is parked |
| `SpanDrainerRetryTests` | Storage | to port | Spans of a failed write are kept and retried, then held back or given up at shutdown |
| `SpanEventsEndpointTests` | Integration | to port | Span events brief and whole; includes an unreadable file reported in the answer |
| `SpanFlushTests` | Storage | to port | Flush leaves live spans unchanged and uses memory by page, not by span |
| `SpanFoldTests` | Storage | to port | Read-only span folding: window, once-only, what is reported unread |
| `SpanIngestionEndpointTests` | Storage | to port | A full span ring takes what fits, reports counts and warns once a second |
| `SpanLogKillTests` | Storage | to port | A kill at any step loses no accepted span and duplicates none |
| `SpanLogRowsTests` | Storage | to port | Span log frame rows round-trip any bytes and refuse malformed rows |
| `SpanLogTests` | Storage | to port | Span log replay, torn and damaged frames, file numbering and flush marks |
| `SpanMergeMemoryTests` | Storage | to port | Merge, flush and list reads hold a few pages on a 256 MB host |
| `SpanMoreFilterTests` | Storage | to port | TraceQL conditions on span events and status text |
| `SpanMoreTests` | Storage | to port | Events and status text are kept byte for byte and shown per answer type |
| `SpanNarrowMapsTests` | Storage | to port | Maps narrowed to named keys answer as the whole map does |
| `SpanPageTests` | Storage | to port | Span pages return spans to the byte and refuse changed or impossible data |
| `SpanPercentileTests` | Storage | to port | Percentiles lie between the shortest and longest duration |
| `SpanQueryTests` | Query | to port | from spans and events: span fields, joint tables and subqueries across sources |
| `SpanReadsTests` | Storage | to port | Every read path equals a plain walk over all spans, with faults reported |
| `SpanRingBackPressureTests` | Storage | to port | The span ring refuses by bytes as well as slots and gives bytes back |
| `SpanRingBytesProbe` | Storage | not needed | Prints what a full ring retains; asserts nothing, byte bound is in SpanRingBackPressureTests |
| `SpanRingRawTests` | Storage | to port | Raw span ring: payload round-trip, claim/publish races, trim and refusal |
| `SpanRowsTests` | Storage | to port | In-memory spans round-trip, share repeated data once and allow lock-free readers |
| `SpanScanTests` | Storage | to port | Span scan returns the newest matches once, with exact floors, limits and budgets |
| `SpanSearchBoundTests` | Storage | to port | A span search holds about a page at peak, not the whole segment |
| `SpanSearchDuplicateSlotTests` | Storage | to port | A duplicated span does not take a result slot |
| `SpanSearchHotTierBoundTests` | Storage | to port | A search returns the newest hot spans without sorting the whole tier |
| `SpanSegmentJoinTests` | Storage | to port | Traces that go on are joined with outlines in files, with gaps said |
| `SpanSegmentStoreTests` | Storage | to port | Span files that are away, merged or expired: flush and read behaviour and cleanup |
| `SpanSegmentTests` | Storage | to port | Span segment file contents, names, counts and damage are independent of flush cuts |
| `SpanStartAheadTests` | Storage | to port | Spans from a clock running ahead are shifted back and keep the sent start |
| `SpanStartIndexTests` | Storage | to port | Every hot span is inside its block's time range or listed as an outlier |
| `SpanStartIndexToleranceProbe` | Storage | not needed | Prints outlier counts and reads per tolerance setting; nothing of behaviour is asserted |
| `SpanStringPoolSourceTests` | Storage | to port | One request cannot fill the service and name string pools |
| `SpanTablesTests` | Storage | to port | Segment lookup tables at edge cases: same trace number, time ends, calls |
| `SpanWalTests` | Storage | to port | Spans are logged before visible and kept until in a segment, through crashes |
| `TeardownWaitNotSetUpTests` | Storage | not needed | Teardown awaits failing to register on out of memory in the span, trace and metric stores |
| `TraceAggregateLockProbe` | Storage | not needed | Prints ingest and aggregate contention figures; the lock rule is in TraceAggregateLockTests |
| `TraceAggregateLockTests` | Storage | to port | Aggregate reads run outside the engine lock and count what they captured |
| `TraceBatchReadTests` | Storage | to port | Many traces read by id: each span once, bounded, losses said per trace |
| `TraceDetailAllocProbe` | Storage | to port | Trace detail and flame graph memory is bounded and does not inflate the hot tier |
| `TraceDetailJsonFaultTests` | Storage | to port | An undecodable attribute map is written empty and a writer error is not masked |
| `TraceDetailOrderingTests` | Storage | to port | Trace spans come in start order across hot and cold, once each |
| `TraceDetailShapeTests` | Integration | bench | The bytes of a trace, its flame graph, a comparison |
| `TraceDetailTranscodeParityTests` | Storage | to port | Trace detail span JSON is byte-equal to the DTO form for random attribute blobs |
| `TraceEngineDamageTests` | Storage | to port | Any single damaged byte makes answers say something is missing |
| `TraceEngineFaultTests` | Storage | to port | Reads say whether missing spans are lost or may return, and nothing else is missing |
| `TraceEngineTests` | Storage | to port | Reads match a walk over all spans through flush, merge, stop and kill |
| `TraceFailedFlushTests` | Storage | to port | A flush that cannot be written loses no span, retries and bounds memory |
| `TraceFilesWorkerTests` | Storage | to port | Background work on span files runs, retries and stops without waiting |
| `TraceFlamegraphDepthTests` | Integration | to port | A flame graph of a trace deeper than 32 levels, and of one past the limit of levels |
| `TraceFlamegraphParityTests` | Storage | to port | Flame graph JSON bytes, extra roots, cycles and depth limit |
| `TraceFlushCadenceTests` | Storage | to port | When the hot tier becomes a segment: age, bytes and log replay age |
| `TraceFlushStartFaultTests` | Storage | to port | A flush that fails to start leaves tier, log and slot unchanged |
| `TraceFlushVisibilityTests` | Storage | to port | Spans of a building flush are visible on every read path |
| `TraceHotTierProbe` | Storage | to port | Retained bytes per span in the hot tier stay under a bound |
| `TraceHotTierWindowTests` | Storage | to port | Pages over unflushed spans read only the top of the window, lock free |
| `TraceInternPoolSaturationTests` | Storage | to port | A full name pool is reported once a minute and drops no span |
| `TraceListFilterBoundTests` | Integration | to port | Duration and status filters on /api/traces, /stream, /query; order of refusal against a closed store |
| `TraceListTierTests` | Storage | to port | Trace list filters answer alike wherever a trace's spans lie |
| `TraceMemoryBudgetTests` | Storage | to port | Trace tier and ring caps in bytes derived from host memory |
| `TraceQLDottedIntrinsicTests` | Storage | to port | Dotted intrinsics such as service.name parse |
| `TraceQLExactValueTests` | Storage | to port | Durations and status literals are read exactly or refused |
| `TraceQLHttpStatusAbsenceTests` | Storage | to port | Spans without an HTTP status match no status comparison |
| `TraceQLMatchBudgetTests` | Storage | to port | Regex matching time is limited per query and the token is checked between spans |
| `TraceQLNegativeLiteralTests` | Storage | to port | Negative and exponent literals, and rejection of unknown characters |
| `TraceQLPagerTests` | Storage | to port | Each trace appears once on a TraceQL list, placed at its earliest span |
| `TraceQLParserDepthTests` | Storage | to port | Deep nesting and long queries are refused, not a stack overflow |
| `TraceQLRootAndRegexTests` | Storage | to port | Root test and =~ / !~ regex semantics, time limit included |
| `TraceQLStringTests` | Storage | to port | String literals and escapes follow Go rules as Tempo does |
| `TraceQLThreeValuedTests` | Storage | to port | Three-valued logic for absent or mismatched attributes |
| `TraceQLUnterminatedStringTests` | Storage | to port | An unclosed string is a parse error, not a crash |
| `TraceQlScanProbe` | Storage | to port | Filtering on the attribute blob equals the dictionary; per-span cost stays bounded |
| `TraceQlSharedWalkProbe` | Storage | not needed | Measures allocation of one shared walk; the behaviour is in SharedAttributeWalkTests |
| `TraceReadReportTests` | Storage | to port | A trace not read whole is reported for its own trace only |
| `TraceReadWholeEndpointTests` | Integration | to port | Incomplete-trace header with held or damaged files and a forced stream deadline |
| `TraceRetentionOverflowTests` | Storage | to port | A huge retention TTL deletes nothing; a sane one still prunes |
| `TraceRingFullAnswerTests` | Integration | to port | Span ring full: 503 with Retry-After, partial success rules over HTTP and gRPC |
| `TraceRootOnlyScanTests` | Storage | to port | The root-only scan hint returns exactly the roots and counts the limit on them |
| `TraceShutdownSeamTests` | Storage | to port | Trace engine teardown waits for flush, compaction and queries; later reads answer empty |
| `TraceSpanInternProbe` | Storage | not needed | Prints retained bytes of repeated names; asserts nothing |
| `TraceSpanInternTests` | Storage | to port | One string per distinct name and service, bounded and shed at flush |
| `TraceSpanSourceTests` | Integration | to port | from spans over both tiers: paging, duplicates, crowded instants, unreadable parts |
| `TraceStoreStatsTests` | Storage | to port | Trace store statistics after a flush plus the hot tier |
| `TraceStoreUnavailableTests` | Integration | to port | Closed, loading or degraded trace store: 503, rules left alone |
| `TraceStreamCursorMathTests` | Integration | to port | Nanosecond start to next page cursor is refused rather than wrapped |
| `TraceStreamEncodingTests` | Integration | to port | SSE rows in the same bytes as GET /api/traces and POST query; indented host; per-row cost |
| `TraceStreamEndpointTests` | Integration | to port | Trace SSE streams: paging, no duplicates, deadline partial, keepalives, errors |
| `TraceStreamKeepaliveTests` | Integration | to port | Keepalives while a slow page is fetched |
| `TraceStreamPageProbe` | Storage | not needed | Prints the cost of stream pages; asserts only that rows come |
| `TraceStreamPagingFloorTests` | Integration | to port | Stream over overlapping files lists every row once, newest first, with short page times |
| `TraceStreamSegmentFailureTests` | Integration | to port | Damaged or held trace files: other rows come and the ending says the list is not whole |
| `TraceTallyTests` | Storage | to port | Count of distinct traces among rows, past its capacity too |
| `TraceWindowStatsTests` | Storage | to port | Window statistics count spans by their own start, across pages and files |
| `UnreadableRegionLogTests` | Storage | to port | Remembered time ranges of unreadable files only grow |

## Part 6: Sign-in and settings

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `ApiKeyScopeTests` | Integration | to port | A manager cannot make or widen a key past their own sight; duplicate key value; stored keys checked in the database |
| `ApiKeyValidateProbe` | Integration | to port | Key check accepts and refuses the same keys; its zero-allocation half is .NET only |
| `AuthRevocationsTests` | Integration | to port | Revocations survive a restart, concurrent changes, session cookie codec and per-server cookie name |
| `AuthSessionTests` | Integration | to port | Session cookie rotation, month idle expiry on a moved clock, replay ends session, open live tail cut |
| `ConfigFileTests` | Integration | to port | config.yml shapes and precedence over environment and command line, reload of a changed file |
| `ConfigurationDocsTests` | Core | to port | Every settable option is in docs/CONFIGURATION.md and the shipped configs |
| `DefaultBasePathTests` | Integration | bench | The pages of the client, their `ETag` and 304, a missing file, a method that is not taken |
| `DiagnosticsBudgetTests` | Integration | to port | /api/diagnostics budgets and refusal counters move; one shared gate for metric and trace engines |
| `DiagnosticsCostTests` | Integration | to port | Settings poll stays cheap: directory walk cached with TTL and single refresh; size breakdown by folder |
| `FileLoggerLifetimeTests` | Integration | to port | File logger stops its writer at shutdown, drops late lines; timestamps and file names ignore host culture |
| `FileLookTests` | Core | to port | A file that cannot be looked at is not "gone": secret keys are never overwritten |
| `FirstAccountAtStartTests` | Integration | to port | Startup log says where the first admin password comes from |
| `KnownProxiesTests` | Integration | to port | X-Forwarded headers only from listed proxies; a wrong list entry is ignored fail-closed and warned |
| `LoginRateLimitTests` | Integration | to port | The eleventh sign-in of a minute from one address is 429; the bench sees only that the limit comes |
| `MissingSpaTests` | Integration | to port | A missing index.html is not cached: one that arrives later is served without restart |
| `OAuthIdentityBindingTests` | Integration | to port | OAuth account bound to the first subject, not the email claim |
| `OAuthProviderAccessTests` | Integration | to port | Google/Microsoft dance against a fake provider: re-check hourly, disabled account, token rotation |
| `PrefixedBasePathTests` | Integration | to port | `Ameto:BasePath`: API, ingest, pages and their base address, a missing file |
| `PrefixedSessionCookieTests` | Integration | to port | `Ameto:BasePath`: the path of the session's cookie, and the renewal there |
| `ProcessCpuSamplerTests` | Storage | to port | CPU use is reported as a share of all processors |
| `ProcessLimitsProcessTests` | Storage | to port | Ameto:Limits processor and memory limits apply to a started process |
| `ProcessLimitsTests` | Core | to port | CPU and memory limit settings: mask arithmetic, container and warning cases, memory counting |
| `RemovedSettingsTests` | Integration | to port | Settings no longer read still start the server and are named in a warning |
| `RetentionAuthorizationTests` | Integration | bench | Who may read and change the terms |
| `RetentionValidationTests` | Integration | bench | Terms out of bounds, and what is kept after a refusal |
| `RightsTakenAwayTests` | Integration | to port | Role or scope removed applies at next request; open live tail cut |
| `RoleTableTests` | Integration | to port | docs/ROLES.md held against every mapped endpoint (needs the route list); bench covers the requests |
| `SavedQueryEndpointTests` | Integration | to port | /api/query/saved ownership and names; also user deletion cascade and concurrent limit in the store |
| `SearchHistoryEndpointTests` | Integration | to port | Search history per scope, pins and eviction; migration of pre-scope and pre-escape databases |
| `SecretProtectorTests` | Core | to port | AES-GCM secrets: round trip, legacy plaintext passes, tampered or wrong key yields empty |
| `StatsPageEndpointsTests` | Integration | to port | Statistics page aggregates; closed store 503, search slots, backfill progress |
| `StorageLimitEndpointTests` | Integration | to port | Storage limit and plan API; disk figures, damaged files, loading store, nothing removed by asking |
| `UrlBasePathTests` | Core | to port | Hand-written base path forms normalise to one pair, full URLs and queries are refused |

## Part 7: Alerts

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `AlertAuthorizationTests` | Integration | bench | Who may read, change, test, silence and acknowledge rules; hidden secrets of channels |
| `AlertChannelSecretTests` | Integration | to port | Channel secrets unreadable under another master key or damaged: kept through saves, nothing sent, warned once; legacy file |
| `AlertDispatcherTests` | Integration | to port | Bytes sent to each channel read off the wire: escaping, group lines, webhook, PagerDuty retries and concurrency |
| `AlertDraftStoreTests` | Integration | to port | AI rule drafts in the database: restart, one per profile, race for the last place, a damaged draft |
| `AlertForSkippedTicksTests` | Integration | to port | "For" counts only ticks that evaluated the rule; restart keeps credit; alert state table migrated in place |
| `AlertFromTracesMatchTests` | Integration | to port | Every spelling of a search of traces counts in a rule what the Traces page lists |
| `AlertFromTracesTwoRootsTests` | Integration | to port | A trace with two roots: a rule with root fields counts what the page lists |
| `AlertGroupKeyTests` | Integration | to port | Alert group key: cut at 256 chars, hash ids kept from old releases, case folding, surrogate pairs |
| `AlertHeaderCountTests` | Integration | to port | Level-less log rule counted from segment headers, also when its time budget is spent |
| `AlertHistoryBudgetTests` | Integration | to port | Try-out history out of time says it is partial and does not hold the search slots (slow store) |
| `AlertLinkTests` | Integration | to port | Link in notifications per channel, culture-free, length limits, public address setting |
| `AlertNonFiniteMetricTests` | Integration | to port | NaN or infinity in a metric window neither fires nor resolves a rule; warned once per rule |
| `AlertPreviewNonFiniteTests` | Integration | to port | A metric rule over a window of NaN alone has no value and no verdict |
| `AlertRegexOutOfTimeTests` | Integration | to port | Regex out of time in a check: incident stays open, fires only on a proven floor, history window marked |
| `AlertRuleFilterTests` | Integration | to port | A saved rule compiles its filter once until edited (not when it compares @t); cache lets go |
| `AlertRuleStoreTests` | Integration | to port | Rules in Ameto.db: alerts.json migration, old row shapes, corrupt row skipped, rollback compatibility |
| `AlertShutdownTests` | Integration | to port | A stopping server resolves no incident: evaluator stops before the engines, late reads are not applied |
| `AlertSmartApiTests` | Integration | to port | Validate, draft, preview and group visibility API; also drives the evaluator and a one-slot busy host, checks stored rules |
| `AlertSmartRuleTests` | Integration | to port | Log rules with measure and groups over a real store at chosen instants: incidents, silences, severity, dead man's switch |
| `AlertTraceCountApiTests` | Integration | to port | traceSearch rule API: kept across old-client PUTs and refused forms; seeds the store and drives the evaluator |
| `AlertTraceMetricApiTests` | Integration | to port | Trace and metric rule save/preview errors and road; old filter text, zero time budget, slow regex, evaluator runs |
| `AlertTraceRuleTests` | Integration | to port | Trace and metric-by-label rules over a real trace store: groups, span limits, cut instants, unreadable segments |
| `AlertUnavailableStoreTests` | Integration | to port | Closed, loading or degraded store is not zero: rules keep state, skips reported once a minute |
| `HttpFlowExecutorTests` | Integration | to port | Multi-step HTTP channel: substitution escaping, extraction JSON/XML/regex, stop on error (fake receiver) |
| `LoopGuardTests` | Integration | to port | Alert loop and peer prober survive a failing error line and a timed-out probe |
| `SignalsCrudTests` | Integration | bench | Rules made, read, changed, deleted |

## Part 8: MCP

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `McpAlertToolTests` | Integration | to port | AI alert tools: drafts approved by admin, limits, service scope; drives evaluator and reads the database |
| `McpAuthorizationTests` | Integration | bench | Who may change the AI settings; a profile's key opens `/mcp` alone |
| `McpBasePathTests` | Integration | to port | `/mcp` and its settings under `Ameto:BasePath` |
| `McpClosedTraceStoreTests` | Integration | to port | A shut trace store is said to be closed by trace tools and preview; log tools go on |
| `McpDocumentMaskingTests` | Integration | to port | Masking inside JSON/XML text values, bounded work on hostile documents (unit) |
| `McpEarlierNameRuleTests` | Integration | to port | An @name masking rule written by an earlier build keeps hiding after being saved again |
| `McpEndpointTests` | Integration | to port | /mcp end to end: tools offered, masking, scope, tokens, audit; reads audit and store internals |
| `McpFilterGuardTests` | Integration | to port | AI filter guard: tokens only as equality operands, hidden paths and keeps (unit) |
| `McpGroupKeyTests` | Integration | to port | Group keys masked by the rules of the events' service; flushes and bounded lookups inside |
| `McpGuaranteeTests` | Integration | to port | Attacks on the masking promises through a real MCP client, answers chained into next calls |
| `McpKeptQueryTests` | Integration | to port | Text of a saved AI query: only conditions changed, hidden values not revealed (unit) |
| `McpLogSearchWindowTests` | Integration | to port | Cursor keeps the first call's window and search; old two-part cursors; print stable across processes |
| `McpMaskingTests` | Integration | to port | Detectors (cards, IIN, IBAN), field rules, tokens, pattern time limits (unit) |
| `McpPublishedToolTests` | Integration | to port | Published tools: list-changed notices, sessions, parameters as values, usage and audit records |
| `McpQueryToolTests` | Integration | to port | logs_query tables show nothing a search hides; tokens and refs chained between calls |
| `McpSavedQueryTests` | Integration | to port | queries_save/list and /api/query/ai: who may save and see, limits; checks the store inside |
| `McpSignalSettingsTests` | Integration | to port | Settings, rules, packs and preview for logs and traces; the preview of a span reads a full day page by page |
| `McpSignalStoreTests` | Integration | to port | AI settings database from an earlier build: read, restart, rollback to that build |
| `McpSilenceTests` | Integration | to port | Two services differing only in hidden values get identical answers to any query (property test) |
| `McpSpanNameQueryTests` | Integration | to port | An @name rule hides span names from tables and plain words; token reused in later queries |
| `McpSpanQueryClosedStoreTests` | Integration | to port | Span query over a shut trace store says so, never "no spans" |
| `McpSpanQueryTests` | Integration | to port | logs_query over spans: rights, scope, masking, partial reads with fake and timed-out stores |
| `McpSpanTableTests` | Integration | to port | Randomised rules: a table of events and spans shows a row as its own source does |
| `McpStalledLogStoreTests` | Integration | to port | Preview over a slow log store says partial, never "no such event" |
| `McpStalledTraceStoreTests` | Integration | to port | Trace tools over a slow store say timed out, never "no such trace" |
| `McpTokenSecretTests` | Integration | to port | Unreadable token secret: server runs, AI endpoint 503 and nothing overwritten; rotate |
| `McpTraceBandTests` | Integration | to port | Trace search finds matches under many other spans in stored files (paging over files) |
| `McpTraceFilterTextTests` | Integration | to port | TraceQL text kept in a rule: reads back the same, scoped, tokens and hidden values (unit) |
| `McpTraceGuardTests` | Integration | to port | Every TraceQL predicate kind is judged by the guard; bounded scope depth (unit) |
| `McpTraceLimitsTests` | Integration | to port | One search slot held and smallest answer budget: trace calls cut and continue |
| `McpTraceMatchBudgetTests` | Integration | to port | One regex matching budget per call: rows sent, cursor, refusal when it cannot advance |
| `McpTraceScanBudgetTests` | Integration | to port | Time budget cutting a trace search between pages or inside a trace loses no row |
| `McpTraceScanTests` | Integration | to port | traces_search pager against engine pages cut short: crowded instants, unreadable files, cursors |
| `McpTraceStopUnderACutInstantTests` | Integration | to port | Filter stop under a cut instant hands on a cursor that says so |
| `McpTraceStoppedFilterOutOfTimeTests` | Integration | to port | Call out of time during regex matching is out of time, not refused or logged |
| `McpTraceStoppedFilterTests` | Integration | to port | A filter the engine stops is a refusal in its words, not a server failure in the log |
| `McpTraceToolsTests` | Integration | to port | Trace tools: masking, scope, tokens across hot and cold tiers, cursor (flushes inside) |
| `McpWithoutTracingTests` | Integration | to port | With tracing off no trace tool is offered anywhere |

## Part 9: Replication

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `PeerProberIdleTests` | Integration | to port | No peers means no prober work; discovery wakes it |
| `ReplicationNodesEndpointTests` | Integration | to port | /api/replication/nodes with peers' pings and shared secret; refused peer leaves no file |
| `ReplicationSegmentEndpointTests` | Integration | to port | Segment push: re-push, conflicts 409, 413, concurrent pushes, files left on disk |
| `SegmentReplicatorStatusTests` | Integration | to port | Sender logs 413/409 reasons from the receiver, with timeout |

## Part 10: Delivery

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `EventLogSinkTests` | Integration | to port | Windows Event Log refusing an entry does not stop the server; only Warning and up goes there |
| `InPlaceUpdateTests` | Integration | to port | Linux self-update is whole or not at all: failure midway, no space, cut-off update undone at start |
| `InstallScriptTests` | Integration | to port | install.sh and install.ps1 run over a fake install: port, data kept, uninstall, rights; config read by server |
| `ReleaseDownloadTests` | Integration | to port | Self-update download over slow or broken links: retries, checksums, deadlines |
| `UpdateAuthorizationTests` | Integration | bench | Who may look for an update and install one |
| `UpdateEndpointTests` | Integration | to port | Docker update button reaches a fake Watchtower, refusal shown, token in no answer |
| `WatchtowerUpdateTests` | Integration | to port | Watchtower handover outcomes against a stub: refused, absent, deadline, double click |
| `WindowsSetupTests` | Integration | to port | setup.exe preparation script, launcher patching and two program folders |

## No part

| Class | Project | State | What it checks, or why it is not needed |
|---|---|---|---|
| `ClefFormatterTests` | Serilog.Sinks.Ameto | stays C# | Serilog sink's CLEF output as the server decoder reads it |
| `DeliveryTests` | Serilog.Sinks.Ameto | stays C# | Sink's batching, retry and handling of server answers |
| `EventLimitTests` | Serilog.Sinks.Ameto | stays C# | Sink's per-event size limits and markers |
| `SelfLogTests` | Serilog.Sinks.Ameto | stays C# | Sink's SelfLog reports of what the server did not store |
