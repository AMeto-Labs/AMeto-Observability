//! The fields that may differ between two servers over the same data. Everything that is not here is compared byte by byte.

use crate::mask::{Kind, Mask, mask};

const MADE_NOW: &str = "the time something was made at during the run";
const SAID_NOW: &str = "the time of the answer";
const THE_DISK: &str = "what is free on the disk of this machine at this moment";
const THE_PROCESS: &str = "the process itself: memory, threads and time it has used";
const PACKED: &str = "sizes of packed files: two writers of the same rows do not pack them to the same byte";
const SERIES: &str = "series come in the order of a hash table whose seed the C# server draws at each start";
const SUMMED: &str = "summed over series in that order, so the last digits move";
const SENT_NOW: &str = "an id of an event sent during the run holds the time it came at";
const IN_THE_BACKGROUND: &str = "each log file gets a count of its events in the background, from a minute after the start on";
const FIRST_START: &str = "made by the first start over a directory of a release that did not have it";
const RANDOM: &str = "drawn anew for each sign-in, so that nobody can guess it";
const ITS_VERSION: &str = "each release says its own";
const THE_PAGE: &str = "a cursor says when its page was asked for, and the next one reads no event that came after";
const TOOK: &str = "how long the call took";
const PLACE: &str = "where the bench put the copy of the directory";

pub const MASKS: &[Mask] = &[
    // The server about itself.
    mask("GET /health", "utc", Kind::Time, SAID_NOW),
    mask("GET /api/stats", "compressedBytes", Kind::Number, PACKED),
    mask("GET /api/stats", "countsSummaries.segments", Kind::Number, IN_THE_BACKGROUND),
    mask("GET /api/stats", "countsSummaries.summarised", Kind::Number, IN_THE_BACKGROUND),
    mask("GET /api/stats", "countsSummaries.asOf", Kind::Time, IN_THE_BACKGROUND),
    mask("GET /api/events/groups", "trackedSince", Kind::Millis, FIRST_START),
    mask("GET /api/diagnostics", "diskFreeBytes", Kind::Number, THE_DISK),
    mask("GET /api/diagnostics", "diskTotalBytes", Kind::Number, THE_DISK),
    mask("GET /api/diagnostics", "systemRamPercent", Kind::Number, "the memory all programs of this machine use"),
    mask("GET /api/diagnostics", "processWorkingSetBytes", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "processPrivateBytes", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "processThreads", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "processStartedAt", Kind::Time, THE_PROCESS),
    mask("GET /api/diagnostics", "processCpuPercent", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "processCpuSeconds", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gcHeapBytes", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gcCommittedBytes", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gcFragmentedBytes", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "managedTotalAllocated", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gen0Collections", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gen1Collections", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gen2Collections", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "gcPauseTotalMs", Kind::Number, THE_PROCESS),
    mask("GET /api/diagnostics", "dataDirectory", Kind::Text, PLACE),
    mask("GET /api/diagnostics", "dataTotalBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "totalCompressedBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "logsStorageBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "metricsStorageBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "tracesStorageBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "databaseStorageBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "otherStorageBytes", Kind::Number, PACKED),
    mask("GET /api/diagnostics", "ingestBufferPooledBytes", Kind::Number, THE_PROCESS),
    mask("* /api/system/update", "currentVersion", Kind::Text, ITS_VERSION),
    mask("* /api/system/update/{action}", "currentVersion", Kind::Text, ITS_VERSION),
    mask("step: mcp: hello", "result.serverInfo.version", Kind::Text, ITS_VERSION),
    mask("GET /api/replication/nodes", "[].lastSeenUtc", Kind::Time, SAID_NOW),
    mask("POST /api/replication/ping", "timestamp", Kind::Time, SAID_NOW),
    mask("* /api/storage-limit", "logBytes", Kind::Number, IN_THE_BACKGROUND),
    mask("* /api/storage-limit", "disk.logsBytes", Kind::Number, IN_THE_BACKGROUND),
    mask("* /api/storage-limit", "disk.path", Kind::Text, PLACE),
    mask("* /api/storage-limit", "disk.totalBytes", Kind::Number, THE_DISK),
    mask("* /api/storage-limit", "disk.freeBytes", Kind::Number, THE_DISK),
    mask("* /api/storage-limit", "disk.otherBytes", Kind::Number, THE_DISK),
    mask("* /api/storage-limit", "disk.metricsBytes", Kind::Number, PACKED),
    mask("* /api/storage-limit", "disk.tracesBytes", Kind::Number, PACKED),
    mask("* /api/storage-limit", "disk.databaseBytes", Kind::Number, PACKED),
    mask("POST /api/retention/run", "ranAt", Kind::Time, SAID_NOW),
    // Signing in.
    mask("POST /api/auth/login", "header:set-cookie", Kind::Times, "a session ends thirty days after the sign-in"),
    mask("POST /api/auth/refresh", "header:set-cookie", Kind::Times, "a session ends thirty days after the sign-in"),
    mask("POST /api/auth/refresh", "token", Kind::Text, "signed with the time it was given at"),
    mask("GET /api/auth/oauth/{provider}", "header:location?state", Kind::Text, RANDOM),
    mask("GET /api/auth/oauth/{provider}", "header:location?code_challenge", Kind::Text, RANDOM),
    mask("GET /api/auth/oauth/{provider}", "header:set-cookie", Kind::Text, RANDOM),
    mask("POST /mcp", "header:mcp-session-id", Kind::Text, "drawn anew for each session"),
    // What was made during the run, and when.
    mask("* /api/users", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/users/{id}", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/users/{id}", "sessions.[].lastUsedAt", Kind::Time, MADE_NOW),
    mask("* /api/users/{id}", "sessions.[].expiresAt", Kind::Time, MADE_NOW),
    mask("* /api/users/oauth-domains/{id}", "createdAt", Kind::Time, MADE_NOW),
    mask("* /api/auth/keys", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/auth/keys/{id}", "createdAt", Kind::Time, MADE_NOW),
    mask("* /api/query/saved", "**.updatedAt", Kind::Time, MADE_NOW),
    mask("* /api/query/saved/{id}", "updatedAt", Kind::Time, MADE_NOW),
    mask("GET /api/query/ai", "[].updatedAt", Kind::Time, MADE_NOW),
    mask("step: mcp logs_search", "result.content.[].text", Kind::Cursor, THE_PAGE),
    mask("step: mcp traces_search", "result.content.[].text", Kind::Cursor, THE_PAGE),
    mask("GET /api/query/ai", "[].savedAt", Kind::Time, MADE_NOW),
    mask("GET /api/alerts/drafts", "[].savedAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/profiles", "**.lastCallAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/profiles/{id}", "**.lastCallAt", Kind::Time, MADE_NOW),
    mask("step: mcp queries_list", "result.content.[].text", Kind::Times, MADE_NOW),
    mask("step: mcp alerts_create", "result.content.[].text", Kind::ShortIds, "the id of the draft it made"),
    mask("GET /api/mcp/activity", "calls.[].id", Kind::Text, SENT_NOW),
    mask("GET /api/mcp/activity", "calls.[].at", Kind::Time, MADE_NOW),
    mask("GET /api/mcp/activity", "calls.[].afterTs", Kind::Text, "the same time, as .NET counts it"),
    mask("GET /api/mcp/activity", "calls.[].elapsedMs", Kind::Number, TOOK),
    mask("POST /api/mcp/tools/test", "text", Kind::Cursor, THE_PAGE),
    mask("POST /api/mcp/tools/test", "elapsedMs", Kind::Number, TOOK),
    mask("* /api/mcp/profiles", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/profiles/{id}", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/tools", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/tools", "**.updatedAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/tools/{id}", "**.createdAt", Kind::Time, MADE_NOW),
    mask("* /api/mcp/tools/{id}", "**.updatedAt", Kind::Time, MADE_NOW),
    mask("GET /api/mcp", "secretCreatedAt", Kind::Time, FIRST_START),
    mask("PUT /api/mcp/settings", "secretCreatedAt", Kind::Time, FIRST_START),
    mask("GET /api/mcp/rules", "[].id", Kind::Text, FIRST_START),
    mask("POST /api/mcp/secret/rotate", "secretCreatedAt", Kind::Time, MADE_NOW),
    mask("* /api/events/deletions", "**.at", Kind::Time, MADE_NOW),
    mask("* /api/events/deletions", "**.finishedAt", Kind::Time, MADE_NOW),
    // Alerts.
    mask("GET /api/alerts/state", "[].evaluatedAt", Kind::Time, "the time a rule was checked at"),
    mask("GET /api/alerts/state", "[].lastFiredAt", Kind::Time, "the time a rule was checked at"),
    mask("GET /api/alerts/state", "[].pendingSince", Kind::Time, "the time a rule was checked at"),
    mask("GET /api/alerts/state", "[].groups.[].*", Kind::Time, "the time a rule was checked at"),
    mask("GET /api/alerts/history", "[].at", Kind::Time, "the time a rule was checked at"),
    mask("* /api/alerts/silences", "**.until", Kind::Time, MADE_NOW),
    mask("* /api/alerts/silences", "**.createdAt", Kind::Time, MADE_NOW),
    mask("POST /api/alerts/preview", "history.points.[].at", Kind::Time, "steps are counted back from the time of the request"),
    mask(
        "step: rule: what the test sent",
        "[].body.rule.id",
        Kind::Text,
        "a rule that is only tried gets an id of its own each time",
    ),
    mask("step: rule: what", "[].body.at", Kind::Time, "the time a notification was sent at"),
    mask("step: rule: what", "[].**", Kind::Times, "the time a notification was sent at, in its text"),
    // Metrics.
    mask("GET /api/metrics/{name}", ".", Kind::Unordered, SERIES),
    mask("POST /api/metrics/query", ".", Kind::Unordered, SERIES),
    mask("POST /api/metrics/expr", ".", Kind::Unordered, SERIES),
    mask("POST /api/metrics/query", "**.points.[].value", Kind::Sum, SUMMED),
    mask("POST /api/metrics/expr", "**.points.[].value", Kind::Sum, SUMMED),
    // Events sent during the run.
    mask("step: sent: ", "id", Kind::Text, SENT_NOW),
    mask("step: live: ", "id", Kind::Text, SENT_NOW),
];
