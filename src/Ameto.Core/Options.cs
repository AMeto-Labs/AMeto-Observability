namespace Ameto.Core;

/// <summary>
/// Retention rules per log level.
/// </summary>
public sealed class RetentionPolicy
{
    private readonly Dictionary<LogLevel, TimeSpan> _rules;

    public static RetentionPolicy Default { get; } = new(new Dictionary<LogLevel, TimeSpan>
    {
        [LogLevel.Verbose]     = TimeSpan.FromDays(90),
        [LogLevel.Debug]       = TimeSpan.FromDays(3),
        [LogLevel.Information] = TimeSpan.FromDays(90),
        [LogLevel.Warning]     = TimeSpan.FromDays(90),
        [LogLevel.Error]       = TimeSpan.FromDays(90),
        [LogLevel.Fatal]       = TimeSpan.FromDays(90),
    });

    public RetentionPolicy(Dictionary<LogLevel, TimeSpan> rules)
    {
        _rules = rules;
    }

    public TimeSpan GetTtl(LogLevel level) =>
        _rules.TryGetValue(level, out var ttl) ? ttl : TimeSpan.FromDays(90);
}

/// <summary>
/// Hot-tier flush configuration.
/// </summary>
public sealed class HotTierOptions
{
    /// <summary>
    /// Maximum size of the hot-tier in bytes before a flush is triggered. Smaller tiers
    /// mean smaller frozen tiers held in RAM while their cold segment is being written,
    /// so the parallel-flush backlog (see StorageEngine) can be deeper for the same memory
    /// ceiling — smoother back-pressure with fewer drops under bursty ingest.
    /// </summary>
    public long MaxSizeBytes { get; init; } = 64 * 1024 * 1024; // 64 MB

    /// <summary>Maximum age of events in the hot-tier before a flush is triggered.</summary>
    public TimeSpan MaxAge   { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often the live WAL is msync'd to disk. This is the durability window for
    /// acknowledged events: a power loss forfeits at most this much accepted ingest
    /// (a process crash forfeits nothing — the page cache survives it). Zero or
    /// negative disables the periodic msync, restoring page-cache-only durability.
    /// </summary>
    public TimeSpan WalFlushInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Number of cold-segment flushes (index build + compress + write) allowed to run in
    /// parallel. Higher = more flush throughput (fewer ingest drops under burst) but more
    /// peak RAM (concurrent index builds). 0 = auto (≈ processor count / 2, capped 2–8).
    /// Tune down on memory-constrained hosts, up on many-core hosts chasing throughput.
    /// </summary>
    public int FlushConcurrency { get; init; } = 0;

    /// <summary>
    /// What ingest does when the hot tier is full and the frozen-tier budget has no room for
    /// another tier — the flush is behind. True (the default): SPILL. Events go on being
    /// acknowledged, into a WAL file of their own under <c>wal/</c> (<c>*.spill</c>) that holds
    /// one tier's worth, and are written into segments once a flush slot is free again. They are
    /// durable from the moment they are acknowledged, like every other event, but not searchable
    /// until then. False: ingest waits for room (<see cref="IngestionOptions.BackPressureWait"/>)
    /// and then answers 503, and the backlog stays in the clients.
    /// </summary>
    public bool SpillEnabled { get; init; } = true;

    /// <summary>
    /// Free space a spill leaves on the volume holding the data directory. A spill file is opened
    /// only while more than this plus one tier is free; below it ingest waits and then answers
    /// 503, as with <see cref="SpillEnabled"/> off, so a long overload fills the disk no further
    /// than this. Default: 1 GiB.
    /// </summary>
    public long SpillMinFreeDiskBytes { get; init; } = 1L * 1024 * 1024 * 1024;
}

/// <summary>
/// Server log-file configuration.
///
/// Running as a Windows Service there is no console, and the Event Log provider
/// installed by <c>AddWindowsService</c> enforces its own <c>Warning</c> minimum —
/// so without a file sink every Information-level diagnostic is silently discarded
/// on exactly the deployment that most needs it.
/// </summary>
public sealed class LoggingOptions
{
    /// <summary>Write a rolling log file under <c>{DataDirectory}/logs</c>. Default: on.</summary>
    public bool FileEnabled { get; init; } = true;

    /// <summary>
    /// Minimum level for the file sink — one of Trace/Debug/Information/Warning/Error/Critical.
    /// Information keeps the periodic memory-attribution line and flush/merge progress, which
    /// is what any RAM or CPU investigation starts from. A string rather than an enum because
    /// Ameto.Core deliberately carries no Microsoft.Extensions.Logging reference (and its own
    /// <see cref="LogLevel"/> is the CLEF event vocabulary, not the host's).
    /// </summary>
    public string FileMinimumLevel { get; init; } = "Information";

    /// <summary>Daily files retained before the oldest are pruned. Default: 7.</summary>
    public int FileRetainDays { get; init; } = 7;
}

/// <summary>
/// Indexing configuration (segment flush-time index building).
/// </summary>
public sealed class IndexingOptions
{
    /// <summary>
    /// Maximum depth when recursively flattening nested structured properties.
    /// Prevents index explosion for deeply nested objects.
    /// Default: 5. Set to 0 to disable nested flattening (only top-level keys indexed).
    ///
    /// <para>Read on both sides of the index: by the builder, which stops walking a property
    /// this many map levels below the top, and by the query executor, which then asks the index
    /// nothing about a deeper path and — below the default — nothing about free text, which
    /// searches <see cref="DefaultMaxPropertyFlattenDepth"/> levels down whatever this says;
    /// such searches read the rows instead. A group does not record the depth it was built
    /// with, so the query side assumes this one for every segment it holds: raising the value
    /// from below 5 makes the queries ask segments written under the lower one about values
    /// they never held, and a segment replicated from a node set lower is asked the same way —
    /// the value has to be the same on every node that replicates (see docs/CONFIGURATION.md).</para>
    /// </summary>
    public int MaxPropertyFlattenDepth { get; init; } = DefaultMaxPropertyFlattenDepth;

    /// <summary>
    /// The flatten depth unless configured, and the deepest the query side ever relies on: a
    /// property path is hinted to the index only within this many levels, and free text is
    /// searched exactly this deep.
    /// </summary>
    public const int DefaultMaxPropertyFlattenDepth = 5;
}

/// <summary>
/// Ingestion request/size limits. All values are byte counts.
/// </summary>
public sealed class IngestionOptions
{
    /// <summary>
    /// Max HTTP body for <c>POST /api/events</c> (CLEF msgpack batch). A request whose
    /// body exceeds this is rejected with 413 before parsing. Default: 4 MB.
    /// </summary>
    public int MaxBatchBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// Max msgpack properties bytes for a single event. An event whose serialised properties
    /// exceed this is dropped (logged with its size, and an Error marker event left in its place),
    /// while the rest of the batch still ingests. Never more than one hot-tier chunk holds (8 MB),
    /// whatever is configured. Default: 64 KB.
    /// </summary>
    public int MaxEventPayloadBytes { get; init; } = 64 * 1024;

    /// <summary>
    /// Max bytes of one event's message template as it is stored (UTF-8): the text of its
    /// message, where the client sent no template apart from it. A longer one is cut to the limit
    /// and its event is stored: the text ends with a mark that says how much of it was kept
    /// (<see cref="EventTextCut"/>), and the event is counted in <c>ingestTruncated</c> of
    /// <c>/api/diagnostics</c>. Never more than 8 MB or less than 4 KB
    /// (<see cref="EventTextCut.MinLimitBytes"/>), whatever is configured; zero or below is 8 MB.
    /// Default: 1 MB.
    /// </summary>
    public int MaxEventMessageBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Max bytes of one event's exception as it is stored: its type, message and stack trace, and
    /// those of its inner exceptions. A longer one is cut to the limit as a longer message
    /// template is (<see cref="MaxEventMessageBytes"/>): its texts share the limit, the short ones
    /// whole and the long ones cut, each with the mark. Never more than 8 MB or less than 4 KB,
    /// whatever is configured; zero or below is 8 MB.
    /// Default: 1 MB — a stack trace of some ten thousand frames.
    /// </summary>
    public int MaxEventExceptionBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Max HTTP body for the OTLP ingest endpoints (<c>/v1/*</c>, <c>/otlp/v1/*</c>, gRPC), and the
    /// max INFLATED size of a gzip-compressed one — a bomb is refused on bytes already written,
    /// never after it has been inflated. Larger → 413 (gRPC: RESOURCE_EXHAUSTED).
    /// Default: 8 MB.
    /// </summary>
    public int MaxOtlpBatchBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// The most one OTLP METRICS batch may decode to, in data points. The batch is weighed before a
    /// point is built, by a walk that allocates nothing: <see cref="DecodedMetricPointBytes"/> a data
    /// point, and a histogram point's arrays at the most they can decode to — 24 B a bucket count,
    /// 16 B a bound, 160 B an exemplar. An ordinary histogram decodes to a third or a quarter of its
    /// weight (its points share their bounds, and the parser reuses its scratch), so a store of wide
    /// histograms sent in large batches may need this raised. A batch weighing more than this many
    /// points is refused 413 (gRPC: RESOURCE_EXHAUSTED) — split it — and nothing of it is ingested
    /// (#126 review F2, NEW-1).
    ///
    /// <para>Why a weight and not just <see cref="MaxOtlpBatchBytes"/>: a metric data point can be two
    /// bytes on the wire and ~125 decoded (~200 from JSON) — measured, 62–67× — and a histogram's
    /// bucket count one byte and 24, so a batch inside the byte limit could decode to ~500 MiB, past a
    /// 512 MB container's whole 384 MiB heap. Its own decode then ran out of memory, which since #125
    /// is answered 503, and the exporter retried it, out of memory every time. Traces are not weighed:
    /// they pass through their bounded ingest ring. Logs expand like this too, and are weighed by a
    /// rule of their own (<see cref="MaxDecodedLogBatchBytes"/>).</para>
    ///
    /// <para>Unset — or 0 or below, which mean the same — <see cref="DefaultMaxOtlpMetricPointsFor"/>:
    /// the request-body share of the heap (<c>MemoryBudgets.IngestBufferBytes</c>) at
    /// <see cref="DecodedMetricPointBytes"/> a point: ~157 000 on a 512 MB container, ~1 048 000 where
    /// the share's 128 MiB cap applies, and never below 131 040, because the share is itself floored
    /// at 16 MiB − 4 KiB (#126 review NEW-7). A positive value always wins, below that or above.</para>
    /// </summary>
    public int? MaxOtlpMetricPoints { get; init; }

    /// <summary>What one decoded metric data point costs, about: an item and its list slot (measured 125 B from protobuf).</summary>
    public const int DecodedMetricPointBytes = 128;

    /// <summary>
    /// The floor of the derived limit: eight OpenTelemetry Collector batches at their default size. It
    /// never binds on a host (#126 review NEW-7): the request-body share is floored at 16 MiB − 4 KiB,
    /// so the derived limit is at least 131 040. It holds only for budgets that were never derived.
    /// </summary>
    public const int MinOtlpMetricPoints = 65_536;

    /// <summary>The configured point limit when it is positive, or the default rule applied to this host.</summary>
    public int EffectiveMaxOtlpMetricPoints =>
        MaxOtlpMetricPoints is > 0 and int explicitPoints ? explicitPoints : DefaultMaxOtlpMetricPointsFor(MemoryBudgets.Current());

    /// <summary>The default point limit as a pure function of the host's budgets. See <see cref="MaxOtlpMetricPoints"/>.</summary>
    public static int DefaultMaxOtlpMetricPointsFor(in MemoryBudgets budgets) =>
        (int)Math.Clamp(budgets.IngestBufferBytes / DecodedMetricPointBytes, MinOtlpMetricPoints, int.MaxValue);

    /// <summary>
    /// The most one LOG batch — <c>POST /api/events</c>, OTLP/HTTP or OTLP/gRPC — may hold decoded,
    /// in bytes. A log batch is decoded whole before any of it is written (the request is answered
    /// only once its events are in the store), and it can decode to far more than its body: a record
    /// costs a staged item besides its properties, an OTLP record's properties begin with a copy of
    /// its resource's attributes, bytes that are not UTF-8 are stored as U+FFFD (three bytes each), and
    /// past a full intern pool a record's template and service are strings of its own. An 8 MiB body
    /// of empty LogRecords decoded to ~540 MB; a 25 KB body of one resource attribute of invalid
    /// UTF-8 over 1 528 empty records, to ~100 MB staged.
    ///
    /// <para>So the decode COUNTS what it holds as it takes it — its arrays before they are grown,
    /// the strings and exceptions it creates — and stops the moment the batch would pass this limit:
    /// refused 413 (gRPC: RESOURCE_EXHAUSTED) — split it — with nothing of it written. Before that, a
    /// body is weighed by a walk that allocates nothing, and refused at once when the weight already
    /// passes the limit: per protobuf record <see cref="DecodedLogRecordBytes"/> plus its own bytes
    /// plus its resource's attribute bytes; per OTLP/JSON record <see cref="DecodedLogRecordBytes"/>
    /// alone (JSON spells a record out at two or three times what it decodes to, and weighed by its
    /// text a JSON batch was refused at a fraction of the content a protobuf one carries); per CLEF
    /// event <see cref="DecodedLogRecordBytes"/>, plus the body. The weight is only that early
    /// refusal and the batch's first reservation; the count is the bound.</para>
    ///
    /// <para>Unset — or 0 or below — <see cref="DefaultMaxDecodedLogBatchBytesFor"/>: the request-body
    /// share of the heap (<c>MemoryBudgets.IngestBufferBytes</c>), and never less than four OTLP
    /// bodies' worth (<c>4 × MaxOtlpBatchBytes</c>, 32 MiB at the default), so that a full OTLP batch
    /// of small records under a kilobyte or two of resource attributes still goes through. A positive
    /// value wins, up to <see cref="MaxDecodedLogBatchBytesCeiling"/> (a batch's payloads are one array).</para>
    /// </summary>
    public long? MaxDecodedLogBatchBytes { get; init; }

    /// <summary>What one decoded log record costs besides its properties, about: its staged item and that item's share of the doubling array that holds it.</summary>
    public const int DecodedLogRecordBytes = 128;

    /// <summary>
    /// The most <see cref="MaxDecodedLogBatchBytes"/> can be: a batch's payloads are one array, of at most
    /// <see cref="Array.MaxLength"/> bytes (0x7FFFFFC7). At int.MaxValue a batch could need an array past that and
    /// still be under its limit: the growth then ran out of memory (503, retried for ever) before its
    /// charge could refuse it as too heavy (413).
    /// </summary>
    public const long MaxDecodedLogBatchBytesCeiling = 0x7FFFFFC7;

    /// <summary>The most <see cref="MaxDecodedLogBytesInFlight"/> can be: 1 TiB, far from where its sums could overflow.</summary>
    public const long MaxDecodedLogBytesInFlightCeiling = 1L << 40;

    /// <summary>The configured decoded-batch limit when it is positive, or the default rule applied to this host.</summary>
    public long EffectiveMaxDecodedLogBatchBytes =>
        MaxDecodedLogBatchBytes is > 0 and long explicitBytes
            ? Math.Min(explicitBytes, MaxDecodedLogBatchBytesCeiling)
            : DefaultMaxDecodedLogBatchBytesFor(MemoryBudgets.Current(), MaxOtlpBatchBytes);

    /// <summary>The default decoded-batch limit as a pure function of the host's budgets. See <see cref="MaxDecodedLogBatchBytes"/>.</summary>
    public static long DefaultMaxDecodedLogBatchBytesFor(in MemoryBudgets budgets, int maxOtlpBatchBytes) =>
        Math.Min(MaxDecodedLogBatchBytesCeiling, Math.Max(budgets.IngestBufferBytes, 4L * Math.Max(maxOtlpBatchBytes, 0)));

    /// <summary>
    /// The most the LOG batches held decoded at once may hold together, in bytes — the requests
    /// waiting out <see cref="BackPressureWait"/> with their batches decoded while the store has no
    /// room. Each batch reserves what it holds against this as its decode takes it (see
    /// <see cref="MaxDecodedLogBatchBytes"/>); a request that would take the total past it is answered
    /// 503 with <c>Retry-After</c> (gRPC: UNAVAILABLE), with nothing of its batch written — before it
    /// decodes anything, or the moment its decode would. Every OTLP exporter and Seq client retries
    /// that. A batch is always taken when no other is held, so no batch is refused for good here.
    ///
    /// <para>Unset — or 0 or below — <see cref="DefaultMaxDecodedLogBytesInFlightFor"/>: an eighth
    /// of the heap's limit (<c>MemoryBudgets.ManagedLimitBytes</c>) — 48 MiB on a 384 MiB heap —
    /// and never less than 16 MiB; 256 MiB where the limit is unknown. It is request memory, out of
    /// the part of the heap the <c>MemoryBudgets</c> shares leave free, and no longer twice the
    /// per-batch limit: that grew eight-fold with <see cref="MaxOtlpBatchBytes"/>, and was 64 MiB,
    /// a sixth of the stand's heap. A positive value wins, up to <see cref="MaxDecodedLogBytesInFlightCeiling"/>.</para>
    /// </summary>
    public long? MaxDecodedLogBytesInFlight { get; init; }

    /// <summary>Share of the heap's limit <see cref="MaxDecodedLogBytesInFlight"/> takes when unset.</summary>
    public const double DecodedLogBytesInFlightFraction = 0.125;

    /// <summary>The configured in-flight bound when it is positive, or the default rule applied to this host.</summary>
    public long EffectiveMaxDecodedLogBytesInFlight =>
        MaxDecodedLogBytesInFlight is > 0 and long explicitBytes
            ? Math.Min(explicitBytes, MaxDecodedLogBytesInFlightCeiling)
            : DefaultMaxDecodedLogBytesInFlightFor(MemoryBudgets.Current());

    /// <summary>The default in-flight bound as a pure function of the host's budgets. See <see cref="MaxDecodedLogBytesInFlight"/>.</summary>
    public static long DefaultMaxDecodedLogBytesInFlightFor(in MemoryBudgets budgets) =>
        budgets.ManagedLimitBytes > 0
            ? Math.Clamp((long)(budgets.ManagedLimitBytes * DecodedLogBytesInFlightFraction), 16L * 1024 * 1024, MaxDecodedLogBytesInFlightCeiling)
            : 256L * 1024 * 1024;

    /// <summary>
    /// How long a log ingest request waits for room in the store before it gives up on what it has
    /// not written. A request is answered only once its events are in the hot tier and its WAL (or a
    /// spilled block's WAL — see <see cref="HotTierOptions.SpillEnabled"/>), so when the store has no
    /// room the request WAITS rather than having its events dropped on the spot, as the ingest ring
    /// it replaced did the instant it was full. Past this wait, a request that wrote nothing is
    /// answered 503 with <c>Retry-After</c> (gRPC: UNAVAILABLE), which every OTLP exporter and the
    /// Seq clients retry; one that wrote part of its batch reports the rest as dropped. Room comes
    /// back in milliseconds whenever a tier swap or a spill file is all it takes, so this binds only
    /// when nothing can take events at all: spilling is off or the disk is at its floor, and every
    /// flush slot is busy. It is the time the request actually spends WAITING, summed over its waits:
    /// writing a long batch, and queueing behind other requests to write, does not use it up.
    /// Default: 2 s — under the 5 s an OpenTelemetry Collector exporter allows a request, with room
    /// for the rest of it.
    /// </summary>
    public TimeSpan BackPressureWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// IGNORED. The slot count of the ingest ring logs used to pass through on their way to the
    /// store; there is no ring any more — a request writes its events itself. Kept so a config file
    /// that sets it still binds; the server says once at startup that it has no effect.
    /// </summary>
    public int? RingCapacity { get; init; }

    /// <summary>
    /// IGNORED. The payload arena of the ingest ring logs used to pass through; there is no ring any
    /// more. Kept so a config file that sets it still binds; the server says once at startup that it
    /// has no effect.
    /// </summary>
    public long? PayloadPoolBytes { get; init; }
}

/// <summary>
/// Initial per-level retention defaults (days). Used only on first run;
/// after that the values live in SQLite and these are ignored.
/// </summary>
public sealed class RetentionConfig
{
    public int VerboseDays     { get; init; } = 90;
    public int DebugDays       { get; init; } = 3;
    public int InformationDays { get; init; } = 90;
    public int WarningDays     { get; init; } = 90;
    public int ErrorDays       { get; init; } = 90;
    public int FatalDays       { get; init; } = 90;
    public int MetricsDays     { get; init; } = 30;
    public int TracesDays      { get; init; } = 14;
}

/// <summary>
/// Software-update check: the server polls the GitHub Releases API and surfaces
/// "new version available" in the UI (Settings → Updates, admin only).
/// The check is a single conditional (ETag) request; 304 responses do not count
/// against the GitHub rate limit. Disable entirely for air-gapped installs.
/// </summary>
public sealed class UpdatesOptions
{
    public bool   Enabled              { get; init; } = true;
    /// <summary>Minutes between checks. Clamped to ≥ 15. Default: 60.</summary>
    public int    CheckIntervalMinutes { get; init; } = 60;
    /// <summary>GitHub "owner/repo" whose Releases are polled.</summary>
    public string GitHubRepository     { get; init; } = "AMeto-Labs/AMeto-Observability";
    /// <summary>
    /// Docker only: address of the Watchtower that replaces this container when an admin clicks
    /// Update, e.g. <c>http://watchtower:8080</c>. Empty (the default) = no button, only a hint.
    /// </summary>
    public string WatchtowerUrl        { get; init; } = "";
    /// <summary>Watchtower's <c>WATCHTOWER_HTTP_API_TOKEN</c>. Without it the address is not used.</summary>
    public string WatchtowerToken      { get; init; } = "";
}

/// <summary>Query-path configuration.</summary>
public sealed class QueryOptions
{
    /// <summary>
    /// Budget for the cross-query cache of decoded segment indexes, charged at each
    /// entry's RETAINED size (expanded postings + dictionaries + bloom bits — several
    /// times the packed sections they decode from). Zero or negative disables it —
    /// every query then re-reads and re-decodes the sections it consults, the
    /// pre-cache behaviour.
    ///
    /// <para>Unset (the default) derives it from memory this process may use:
    /// <c>min(256 MB, 15 % of the managed-heap limit)</c> — the cache is mostly managed postings,
    /// so it is a share of the GC's limit (384 MB in a 512 MB container, giving 57 MB), not of
    /// the container — see <see cref="MemoryBudgets"/>. The flat
    /// 256 MB this replaces was half of a 512 MB host on its own, before the engine's own
    /// tiers and index builds asked for anything. An explicit value always wins, including
    /// a value larger than the derived one.</para>
    /// </summary>
    public long? IndexCacheBytes { get; init; }

    /// <summary>The configured budget, or the one derived from available memory when unset.</summary>
    public long EffectiveIndexCacheBytes => IndexCacheBytes ?? MemoryBudgets.Current().IndexCacheBytes;

    /// <summary>
    /// Budget for the cache of the regular expressions filters run (<c>regexMatch</c>,
    /// <c>regexExtract</c>), charged at each pattern's weight: what building it allocated, plus
    /// what its automaton has grown to — 32 MB once at its cap. Past it, the patterns asked for
    /// longest ago go first, down to three quarters of it. A query running and an open live tail
    /// keep theirs until they end, and an alert rule keeps its own between checks, whatever this
    /// cache lets go.
    ///
    /// <para>Unset (the default) derives it from memory this process may use:
    /// <c>min(64 MB, 12 % of the managed-heap limit)</c>, and no less than 8 MB — 46 MB in a 512 MB
    /// container, 64 MB where the runtime reports no limit. An explicit value always wins; 0 keeps
    /// only the pattern asked for last, and a value below 0 is taken as 0.</para>
    /// </summary>
    public long? RegexCacheBytes { get; init; }

    /// <summary>The configured regex cache budget, or the one derived from available memory when unset.</summary>
    public long EffectiveRegexCacheBytes => RegexCacheBytes ?? MemoryBudgets.Current().RegexCacheBytes;

    /// <summary>
    /// Ceiling on the NATIVE part of the cache — the segment bloom filters' bits, which are
    /// <c>NativeMemory</c> and so sit outside the GC's hard limit that
    /// <see cref="EffectiveIndexCacheBytes"/> is a share of. Whichever ceiling is reached first
    /// evicts from the LRU tail.
    ///
    /// <para><b>The rule: an explicitly configured <see cref="IndexCacheBytes"/> may raise this
    /// ceiling — to 20 % of the budget set — but never above
    /// <see cref="MemoryBudgets.IndexCacheNativeMaxFraction"/> of the PHYSICAL limit, because a
    /// budget says how much memory this component may hold and only the host says how much of it
    /// may be pinned where no collection can reach it.</b></para>
    ///
    /// <para>Both halves are needed. Held fixed, the ceiling silently capped the cache of anyone
    /// who deliberately raised the budget — at the measured worst-case native share of an entry
    /// (8.3 %) a 96 MB ceiling starts binding at roughly 1.2 GB of configured cache, and past that
    /// every insert evicts the LRU tail while <c>indexCacheBytes</c> sits far below
    /// <c>indexCacheBudgetBytes</c> and the hit rate never improves. Scaled without a reference to
    /// the host, it let the managed knob move NATIVE bytes without bound: in a 512 MB container a
    /// 1 GB budget asked for 204 MB of bloom bits — 40 % of the box, outside the GC's hard limit
    /// and unreclaimable by the RAM pressure path, which is the class of defect the backstop
    /// exists for.</para>
    ///
    /// <para>It never follows the budget DOWN — a small configured cache keeps the derived
    /// backstop — and every figure in the rule is a share of the PHYSICAL limit, because that is
    /// where these bytes live. An eviction this ceiling causes is counted separately
    /// (<c>indexCacheNativeEvicted</c>), since it is otherwise invisible. See
    /// <see cref="MemoryBudgets"/>.</para>
    /// </summary>
    public long EffectiveIndexCacheNativeBytes => IndexCacheNativeBytesFor(MemoryBudgets.Current());

    /// <summary>
    /// That same rule as a pure function of the host's budgets, so it can be checked at 512 MB and
    /// at 64 GB without a machine of each size — the shape
    /// <see cref="MemoryBudgets.Derive(long, long)"/> already uses for the budgets themselves.
    ///
    /// <para>A host that could not report a physical limit gets no scaling at all: with nothing
    /// real to clamp against, the backstop is the only figure anchored to anything.</para>
    /// </summary>
    public long IndexCacheNativeBytesFor(in MemoryBudgets budgets)
    {
        long derived = budgets.IndexCacheNativeBytes;
        if (IndexCacheBytes is not > 0) return derived;

        long scaled = (long)(IndexCacheBytes.Value * MemoryBudgets.IndexCacheNativeEntryShare);
        long host   = budgets.PhysicalLimitBytes > 0
            ? (long)(budgets.PhysicalLimitBytes * MemoryBudgets.IndexCacheNativeMaxFraction)
            : derived;

        // Max last: the clamp may only lower a SCALED ceiling, never cut into the backstop.
        return Math.Max(derived, Math.Min(scaled, host));
    }

    /// <summary>
    /// Drop cached segment indexes that no query has read for this long. Without it the only
    /// thing that ever removes an entry is budget pressure, so a server that answers one wide
    /// query and then goes quiet keeps those postings and native bloom bits resident for the
    /// rest of its life — the single biggest avoidable chunk of steady-state RSS on a small
    /// host. Zero or negative turns it off (budget pressure only). Default: 10 minutes.
    /// </summary>
    public TimeSpan IndexCacheIdleEvict { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Wall-clock budget for one search. A query that exceeds it is stopped and the client
    /// is told so — rather than the request occupying a core until the browser tab is
    /// closed, which is what an unbounded scan over an unbounded window did. Zero or
    /// negative removes the budget. Default: 60 s.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How many searches may run at once. Each one memory-maps segments and decompresses
    /// blocks in parallel, so a handful of dashboards refreshing together could take the
    /// whole box; past this limit a request is refused quickly (503 + Retry-After) instead
    /// of everything crawling. 0 = auto (processor count, clamped 2..16), negative =
    /// unlimited.
    /// </summary>
    public int MaxConcurrent { get; init; }

    /// <summary>How long a request waits for a slot before it is refused. Default: 5 s.</summary>
    public TimeSpan QueueWait { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Live-tail (<c>GET /api/events/live</c>) pacing. A tail no longer polls on a timer: it
/// waits to be told that something was written, so these bound how often it MAY look, not
/// how often it does.
/// </summary>
public sealed class LiveTailOptions
{
    /// <summary>
    /// Floor between two polls of one tail. Under load a tail is signalled continuously, and
    /// without a floor it would re-query as fast as the searches complete — each one taking a
    /// search slot. This is the ceiling on that cost, and it doubles as the batching window:
    /// events arriving inside it are delivered together by the next poll. Default: 100 ms.
    /// </summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Longest a parked tail waits before looking anyway. It bounds the keepalive interval —
    /// proxies drop idle connections — and is the safety net that limits how long a missed
    /// wake-up could hide an event. Default: 5 s.
    /// </summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Events one poll may deliver before the next poll continues from its cursor. Default: 500.</summary>
    public int PageSize { get; init; } = 500;
}

/// <summary>Distributed-tracing settings that an operator may want to touch.</summary>
public sealed class TracesOptions
{
    /// <summary>
    /// What to do about segments written before the trace-id index existed:
    /// <c>Off</c>, <c>Idle</c> (default) or <c>Eager</c>.
    ///
    /// <para>A string rather than the enum itself so the YAML stays readable and an unknown value
    /// degrades to the default instead of failing to bind — this is a performance switch, and a
    /// typo in it must not stop the server from starting.</para>
    /// </summary>
    public string IndexBackfill { get; init; } = "Idle";

    /// <summary>
    /// Write the v4 segment format, which omits the per-segment trace index and is ~40% smaller.
    ///
    /// <para>A ONE-WAY DOOR, and off by default for that reason. Reading v4 costs nothing and is
    /// always on. Writing it means any binary older than this one, meeting those files, deletes
    /// them — it reads an unknown version as corruption. Turn this on only when every node that
    /// might read this data runs this build or newer, and only when you would not roll back.</para>
    /// </summary>
    public bool SegmentFormatV4 { get; init; }

    /// <summary>
    /// The off switch for the trace-id index itself, as opposed to <see cref="IndexBackfill"/>,
    /// which only decides whether OLD segments are migrated into it.
    ///
    /// <para>THE ROLLBACK HAS TO BE REACHABLE BY THE PERSON WHO NEEDS IT. The design's safety
    /// argument is that coverage can be dropped to empty at any moment and the engine goes back to
    /// scanning, which is how it behaved before this feature — but that was only true from a test
    /// seam, so an operator watching a trace return too few spans at three in the morning had no
    /// way to take it. Setting this to false and restarting withdraws every claim in one generation
    /// and closes every run.</para>
    ///
    /// <para>It costs speed and nothing else. No span is rewritten, no <c>.trc</c> is touched, and
    /// the <c>.tix</c> files are left where they are — turning it back on re-covers what the
    /// backfill re-indexes, at whatever pace <see cref="IndexBackfill"/> allows.</para>
    /// </summary>
    public bool IndexEnabled { get; init; } = true;

    // ── Memory ────────────────────────────────────────────────────────────────
    //
    // THE SPAN COUNTS THESE REPLACE were the same numbers on a 512 MB container and a 64 GB host:
    // a 50 000-span hot tier, a 120 000-span compaction pass and a 65 536-slot ring, whatever a
    // span weighed. An ordinary eight-attribute span is ~540 B in the tier; one carrying a SQL
    // statement or a stack is 5-10 KB, so the same 50 000 was 27 MB or 500 MB. Every default
    // below is min(what it has always been, a share of what this process may use), so a host with
    // room for the caps behaves exactly as it did.

    /// <summary>
    /// Bytes the trace hot tier may hold before a flush is forced, counted as the tier's own
    /// estimate of each span it takes in (<c>TraceStorageEngine.HotSpanBytes</c>: a fixed
    /// per-span cost plus the attribute blob). Whichever comes first — this or the 50 000-span
    /// cap — flushes. Unset: <see cref="MemoryBudgets.TraceHotTierBytes"/>, a share of the
    /// managed-heap limit capped at the 27 MB that IS 50 000 ordinary spans, so a large host
    /// flushes on the cadence it always did.
    /// </summary>
    public long? HotTierMaxBytes { get; init; }

    /// <summary>
    /// Bytes one compaction pass may materialise — the spans of every segment it merges, read
    /// back. The planner admits segments against it, and the pass stops loading once it is
    /// spent. A segment is a compaction candidate below half of it, so the largest two
    /// candidates always fit one pass. Unset: <see cref="MemoryBudgets.TraceMergeBytes"/>, capped
    /// at the 73 MB that is the 120 000 spans a pass always held.
    /// </summary>
    public long? MergeBudgetBytes { get; init; }

    /// <summary>
    /// Slots in the span ingest ring. Rounded up to a power of two and clamped to
    /// [1 024, 4 194 304]. Unset: 65 536, what the ring has always had. This used to be
    /// unreachable: the ring was registered with its parameterless constructor.
    /// </summary>
    public int? RingCapacity { get; init; }

    /// <summary>
    /// The most the spans waiting in the ingest ring may weigh, in bytes: past it the ring refuses
    /// a span whatever slots are free (back-pressure by bytes, not by count). 65 536 ordinary spans
    /// weigh ~36 MB; the same slots of spans carrying 10 KB of attributes, ~650 MB.
    ///
    /// <para>Unset: <b>what the full ring held of ordinary spans, restated in bytes</b> —
    /// <see cref="EffectiveRingCapacity"/> × <see cref="OrdinaryRingSpanBytes"/>, 36.7 MB at the
    /// default 65 536 slots — so a host with room for the caps absorbs exactly the burst it always
    /// did, and a heavy burst no longer buys eighteen times that. A host whose hot-tier budget is
    /// below its cap gets the same fraction of it: 27.4 MB on the 512 MB stand.</para>
    /// </summary>
    public long? RingMaxBytes { get; init; }

    /// <summary>
    /// What one ordinary span (eight attributes, a 375-byte blob) weighs waiting in the ring —
    /// <c>SpanRingBytesProbe</c> reads 560-562 B. The unit <see cref="RingMaxBytes"/>' default is
    /// counted in.
    /// </summary>
    public const int OrdinaryRingSpanBytes = 560;

    /// <inheritdoc cref="RingMaxBytes"/>
    public long EffectiveRingMaxBytes => RingMaxBytesFor(MemoryBudgets.Current());

    /// <inheritdoc cref="RingMaxBytes"/>
    public long RingMaxBytesFor(in MemoryBudgets budgets)
    {
        if (RingMaxBytes is { } explicitBytes && explicitBytes > 0) return explicitBytes;
        double hostShare = Math.Min(1.0, HotTierMaxBytesFor(in budgets) / (double)MemoryBudgets.TraceHotTierCapBytes);
        return (long)((long)EffectiveRingCapacity * OrdinaryRingSpanBytes * hostShare);
    }

    /// <summary>The ring's slot count when nothing is configured.</summary>
    public const int DefaultRingCapacity = 1 << 16;

    private const int MinRingCapacity = 1 << 10;
    private const int MaxRingCapacity = 1 << 22;

    /// <inheritdoc cref="HotTierMaxBytes"/>
    public long EffectiveHotTierMaxBytes => HotTierMaxBytesFor(MemoryBudgets.Current());

    /// <summary>
    /// The pure function behind <see cref="EffectiveHotTierMaxBytes"/>, so the arithmetic can be
    /// checked at 384 MB and 64 GB without a machine of each — the shape
    /// <see cref="MetricsOptions.HotTierBytesFor"/> already has.
    /// </summary>
    public long HotTierMaxBytesFor(in MemoryBudgets budgets) =>
        HotTierMaxBytes is { } explicitBytes && explicitBytes > 0 ? explicitBytes : budgets.TraceHotTierBytes;

    /// <inheritdoc cref="MergeBudgetBytes"/>
    public long EffectiveMergeBudgetBytes => MergeBudgetBytesFor(MemoryBudgets.Current());

    /// <inheritdoc cref="MergeBudgetBytes"/>
    public long MergeBudgetBytesFor(in MemoryBudgets budgets) =>
        MergeBudgetBytes is { } explicitBytes && explicitBytes > 0 ? explicitBytes : budgets.TraceMergeBytes;

    /// <inheritdoc cref="RingCapacity"/>
    public int EffectiveRingCapacity =>
        (int)System.Numerics.BitOperations.RoundUpToPowerOf2(
            (uint)Math.Clamp(RingCapacity is { } slots && slots > 0 ? slots : DefaultRingCapacity,
                             MinRingCapacity, MaxRingCapacity));

    // ── Compaction ────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether cold segments are merged by STREAMING them — a k-way merge that holds a block per
    /// source rather than every span of every source. On by default. With it, what a merge holds no
    /// longer grows with what it merges, so <see cref="MergeBudgetBytes"/> bounds the merge's side
    /// state and its read side instead of the merged spans, and full flushes merge on a small host
    /// too. <c>false</c> is the rollback: every merge then materialises its spans as it always did,
    /// and full flushes stay unmerged wherever the budget cannot hold two of them.
    /// </summary>
    public bool StreamingCompaction { get; init; } = true;

    /// <summary>
    /// How old a cold segment's newest span must be before a streaming merge takes it. Unset:
    /// <see cref="DefaultCompactionMinAge"/>; <c>00:00:00</c> merges as soon as there is something to
    /// merge.
    ///
    /// <para><b>WHY THERE IS AN AGE AT ALL.</b> It was the span statistics: per-service latency, the
    /// error rate and every trace alert rule counted each segment's <c>.stats</c> sidecar WHOLE, so a
    /// window touching a merged segment counted the hour it covers. They no longer do — a window's
    /// edges cut a segment block by block (the sidecar's format 2) — and what is left is the service
    /// graph, whose edges still come from each segment's <c>.svcgraph</c> whole. Leaving the newest
    /// hour as flushes keeps a recent window's graph as close as it was; the age can go once the graph
    /// is cut at the edges too.</para>
    /// </summary>
    public TimeSpan? CompactionMinAge { get; init; }

    /// <summary>
    /// How long the trace hot tier accumulates before the periodic check writes it to a segment.
    /// Unset: <see cref="DefaultHotTierFlushAge"/>; <c>00:00:00</c> is the old cadence — any tier
    /// of 500 spans or more on every 30-second check. The tier is still written as soon as it
    /// reaches <see cref="HotTierMaxBytes"/> or 50 000 spans, and at one hour whatever its size;
    /// every span in it is durable in <c>spans.wal</c> and queryable meanwhile.
    ///
    /// <para><b>WHY.</b> At a hundred spans a second the old cadence wrote a ~3 000-span segment
    /// every 30 seconds — 120 an hour — and the tier never came near its budget. Each segment is a
    /// sort, an LZ4-HC pass, four sidecars, an index run and an fsync, and one more file for every
    /// wide query, the index and compaction. Five minutes is ~30 000 spans of the same traffic.</para>
    /// </summary>
    public TimeSpan? HotTierFlushAge { get; init; }

    /// <summary>What <see cref="HotTierFlushAge"/> is when nothing is configured: five minutes.</summary>
    public static readonly TimeSpan DefaultHotTierFlushAge = TimeSpan.FromMinutes(5);

    /// <inheritdoc cref="HotTierFlushAge"/>
    public TimeSpan EffectiveHotTierFlushAge =>
        HotTierFlushAge is { } age && age >= TimeSpan.Zero ? age : DefaultHotTierFlushAge;

    /// <summary>What <see cref="CompactionMinAge"/> is when nothing is configured: one hour.</summary>
    public static readonly TimeSpan DefaultCompactionMinAge = TimeSpan.FromHours(1);

    /// <inheritdoc cref="CompactionMinAge"/>
    public TimeSpan EffectiveCompactionMinAge =>
        CompactionMinAge is { } age && age >= TimeSpan.Zero ? age : DefaultCompactionMinAge;
}

/// <summary>
/// Metric storage sizing — every ceiling the metric engine used to spell as a literal.
///
/// <para><b>What was wrong with the literals.</b> <c>HotFlushThreshold = 500_000</c>,
/// <c>MinFlushPoints = 50_000</c>, <c>ExemplarsPerMetric = 4_000</c>,
/// <c>MaxTrackedSeries = 50_000</c>, <c>MaxLabelValuesPerKey = 2_000</c> and the log's 8 MB
/// initial capacity were the same number on a 512 MB container and a 64 GB host, and nothing in
/// the metrics module consulted <see cref="MemoryBudgets"/> at all. Worst case at those defaults
/// is 20 MB of gauge points or <b>84 MB of histogram points</b> before a flush, plus 832 KB of
/// exemplars per metric NAME (4 000 x <see cref="MetricsOptions.ExemplarBytes"/>) with no cap on
/// the number of names — inside a GC heap hard limit of 384 MB, next to a 48 MB index cache and a
/// 16 MB log tier.</para>
///
/// <para><b>A host large enough for the caps behaves exactly as it did</b> — with one deliberate
/// exception. Every derived default below is <c>min(what it has always been, a share of what this
/// process may use)</c>, and <see cref="MemoryBudgets.MetricHotTierCapBytes"/> is today's
/// 500 000-point threshold restated in bytes. So the flush cadence changes on a constrained host
/// and nowhere else. <see cref="ExemplarsPerMetric"/> is the exception: 4 000 slots could only
/// ever be a default while nothing bounded the number of rings, and 4 000 x
/// <see cref="MaxExemplarMetrics"/> x <see cref="ExemplarBytes"/> is 213 MB of retained memory
/// that no tier accounting and no <c>Shed()</c> can reach. It derives on every host.</para>
///
/// <para><b>Points are not the unit.</b> A 16-bucket histogram point carries its own
/// <c>long[]</c> and weighs 4.3x a scalar point, so a point count cannot bound memory. The tier
/// spends bytes; <c>MetricStorageEngine.EstimatedPointBytes</c> is what a point costs.</para>
/// </summary>
public sealed class MetricsOptions
{
    /// <summary>
    /// Bytes the hot tier may hold before a flush is forced. Unset: a share of the managed-heap
    /// limit, capped at <see cref="MemoryBudgets.MetricHotTierCapBytes"/>.
    /// </summary>
    public long? HotTierBytes { get; init; }

    /// <summary>
    /// The bar a PERIODIC tick has to clear to write files at all — below it the tier keeps
    /// accumulating, because the points are already durable in the write-ahead log and a file per
    /// metric name is not worth writing for a handful of them. Unset: a tenth of
    /// <see cref="HotTierBytes"/>, which is exactly the old 50 000 points at the old threshold.
    /// </summary>
    public long? MinFlushBytes { get; init; }

    /// <summary>
    /// Initial capacity of <c>metrics.wal</c>. Unset: the hot-tier budget, <b>capped at the 8 MB
    /// this has always been</b> — so it can only ever make the file smaller, on a host whose tier
    /// budget is smaller than that.
    ///
    /// <para>Sizing it UP to the tier budget is the other half of the idea and is deliberately
    /// not the default: it would save two unmap/remap cycles under the append lock on a busy
    /// host, and leave every quiet install a 20-32 MB file at rest for the life of the
    /// deployment, since the log never shrinks below the capacity it was opened with. The bound
    /// that would make a pre-sized log a ceiling rather than a floor — a bounded growth increment
    /// instead of doubling — belongs to the package that owns the log's locking. Set this
    /// explicitly to pre-size.</para>
    /// </summary>
    public long? WalInitialBytes { get; init; }

    /// <summary>
    /// What one chunk of a metric rewrite — a compaction, a same-granularity merge, a rollup — may
    /// hold in memory: the points it decodes, their bucket arrays, and the section it writes them back
    /// as. Unset: <see cref="MemoryBudgets.TraceMergeBytes"/>, the trace compaction pass's share
    /// (24.2 MB in a 512 MB container, 73 MB with room, never below 16 MiB), taken IN TURN with the trace pass through
    /// <see cref="BackgroundRewriteGate"/> rather than beside it, so at most one background rewrite
    /// holds its working set at a time (#125).
    ///
    /// <para>A chunk used to be bounded by series count alone (512), so its weight was whatever those
    /// series' histories weighed: on the 512 MB stand one FiveMin chunk of a histogram reached ~200 MB
    /// at peak and the compaction failed with an OutOfMemoryException on every pass. A metric larger
    /// than the budget is now rewritten in more, smaller chunks — more output files, the same points.
    /// </para>
    /// </summary>
    public long? RewriteBudgetBytes { get; init; }

    /// <summary>
    /// How long the tier may hold points before a flush becomes due regardless of size. Matches
    /// the rollup's own first cutoff, so nothing waits longer because of this. Default: 1 h.
    /// </summary>
    public TimeSpan MaxHotAge { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How often the flush loop asks whether the tier has earned its files. A CHECK interval, not
    /// a flush interval — durability belongs to the log. Default: 60 s.
    /// </summary>
    public TimeSpan FlushCheckInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Exemplars kept per metric name, for metric-to-trace jumps. Unset: derived so that
    /// <see cref="MaxExemplarMetrics"/> full rings fit in half the hot-tier budget, clamped to
    /// [64, 4 000].
    ///
    /// <para><b>A value set here is honoured only as far as half the tier can hold ONE ring of
    /// it</b>, and is lowered to that depth beyond — the budget is a quantity of bytes, and the
    /// ring count cannot fall below 1 to pay for a deeper ring. 50 000 on a 4 MB tier is
    /// 10.4 MB retained against a 2 MB budget; it is given the 9 615 slots the budget buys.</para>
    ///
    /// <para><b>The derivation spends against the ceiling the engine enforces, and that is the
    /// whole point.</b> It used to divide by a private "this many names actually carry exemplars"
    /// assumption of 32 while <see cref="MaxExemplarMetrics"/> let 256 rings exist — so the bound
    /// in the sentence above was false by 8x, and by 13x once the real per-entry cost was counted.
    /// A ring is never pruned, never aged out, invisible to the tier's byte accounting and out of
    /// reach of <c>Shed()</c>, so <see cref="MaxExemplarMetrics"/> x this x
    /// <see cref="ExemplarBytes"/> is memory retained for the life of the process. If a
    /// deployment wants deeper rings, it lowers <see cref="MaxExemplarMetrics"/> — the product is
    /// the budget, and the two knobs trade against each other inside it.</para>
    /// </summary>
    public int? ExemplarsPerMetric { get; init; }

    /// <summary>
    /// How many metric names may own an exemplar ring. <b>New ceiling:</b> there was none, and a
    /// ring is allocated at full capacity the first time a name carries an exemplar, so an
    /// instrumentation change could add rings until the heap ran out. Past this, exemplars for
    /// further names are dropped — a correlation hint, never data. Default: 256.
    ///
    /// <para>This is the divisor <see cref="ExemplarsPerMetricFor"/> spends the exemplar budget
    /// against, so raising it makes every ring proportionally shallower rather than claiming more
    /// memory, and lowering it makes them deeper. <b>Past the point where that would take a ring
    /// below <c>MinExemplarsPerMetric</c></b> — 64 slots, under which a ring stops being worth
    /// keeping — the depth cannot give way any further and the COUNT does instead: see
    /// <see cref="MaxExemplarMetricsFor"/>, which is the number of rings the engine really
    /// admits. Names past THAT are refused exactly as they are past this cap.</para>
    ///
    /// <para>Without that second clamp the sentence above was false wherever the floor binds —
    /// about 756 rings on the 512 MB stand. An operator raising this to 5 000 to admit more
    /// exemplar-carrying instruments, which is the case the cap exists for, got
    /// 5 000 x 64 x 208 B = 66 MB of rings on a 384 MB heap: resident for the life of the
    /// process, never pruned or aged out, invisible to <c>ShedableBytes</c> and unreachable by
    /// <c>Shed()</c>. The same setting now claims the 10 MB the derivation names.</para>
    /// </summary>
    public int MaxExemplarMetrics { get; init; } = 256;

    /// <summary>Distinct values remembered per label key, per metric, for the Explore catalog.</summary>
    public int MaxLabelValuesPerKey { get; init; } = 2_000;

    /// <summary>Distinct label-set hashes counted per metric before cardinality stops rising.</summary>
    public int MaxTrackedSeriesPerMetric { get; init; } = 50_000;

    /// <summary>One scalar point's cost in the tier. See <c>MetricStorageEngine.HotPointBytes</c>.</summary>
    private const int ScalarPointBytes = 64;

    /// <summary>
    /// What ONE exemplar costs once it is in a ring, retained: the 8-byte slot in the ring array,
    /// the 56-byte <c>ExemplarSample</c> it points at (a sealed class — 16 B header, a
    /// <c>long</c>, a <c>double</c> and three references), and the two id strings the OTLP parser
    /// hex-encodes fresh for every exemplar and the sample then holds alive — 88 B for a 32-char
    /// trace id and 56 B for a 16-char span id. 8 + 56 + 88 + 56 = 208.
    ///
    /// <para><c>ExemplarSample.Labels</c> is not in the figure because the ring retains no label
    /// set of its own: <c>MetricStorageEngine.AddExemplars</c> files the SERIES' canonical
    /// <c>LabelSet</c> — <c>HotSeries.Labels</c>, the instance the series' key already holds —
    /// rather than the fresh instance the OTLP parser builds per data point. That was not true
    /// when this constant was written: the ring took <c>item.Labels</c>, nothing else kept it,
    /// and an entry really cost 860 B here — weighed, 52.5 MB for 64 000 entries where the
    /// canonical set reads 13.5 MB. The claim is now the engine's behaviour and
    /// <c>MetricHotTierRetentionProbe.An_exemplar_does_not_retain_its_points_label_set</c> holds
    /// it there by feeding a distinct, freshly-stringed label set per point and weighing the
    /// heap.</para>
    ///
    /// <para>This was 120 — the slot and the two ids with the sample itself forgotten, 1.7x low
    /// on a figure the ring budget divides by. <c>MetricHotTierRetentionProbe</c> now fills rings
    /// and weighs the heap rather than taking anyone's word for it.</para>
    /// </summary>
    public const int ExemplarBytes = 208;

    private const int  MaxExemplarsPerMetricCap = 4_000;
    private const int  MinExemplarsPerMetric    =    64;
    private const long WalInitialCapBytes       = 8L * 1024 * 1024;
    private const long MinWalInitialBytes       = 1L * 1024 * 1024;

    /// <inheritdoc cref="HotTierBytes"/>
    public long EffectiveHotTierBytes => HotTierBytesFor(MemoryBudgets.Current());

    /// <summary>
    /// The pure function behind <see cref="EffectiveHotTierBytes"/>, so the arithmetic can be
    /// checked at 384 MB, 4 GB and 64 GB without a machine of each size — the shape
    /// <see cref="MemoryBudgets.Derive(long, long)"/> already uses.
    /// </summary>
    public long HotTierBytesFor(in MemoryBudgets budgets) =>
        HotTierBytes is { } explicitBytes && explicitBytes > 0 ? explicitBytes : budgets.MetricHotTierBytes;

    /// <inheritdoc cref="MinFlushBytes"/>
    public long EffectiveMinFlushBytes => MinFlushBytesFor(MemoryBudgets.Current());

    /// <inheritdoc cref="MinFlushBytes"/>
    public long MinFlushBytesFor(in MemoryBudgets budgets) =>
        MinFlushBytes is { } explicitBytes && explicitBytes > 0
            ? explicitBytes
            : Math.Max(ScalarPointBytes, HotTierBytesFor(in budgets) / 10);

    /// <inheritdoc cref="WalInitialBytes"/>
    public long EffectiveWalInitialBytes => WalInitialBytesFor(MemoryBudgets.Current());

    /// <inheritdoc cref="WalInitialBytes"/>
    public long WalInitialBytesFor(in MemoryBudgets budgets) =>
        WalInitialBytes is { } explicitBytes && explicitBytes > 0
            ? explicitBytes
            : Math.Clamp(HotTierBytesFor(in budgets), MinWalInitialBytes, WalInitialCapBytes);

    /// <inheritdoc cref="RewriteBudgetBytes"/>
    public long EffectiveRewriteBudgetBytes => RewriteBudgetBytesFor(MemoryBudgets.Current());

    /// <inheritdoc cref="RewriteBudgetBytes"/>
    public long RewriteBudgetBytesFor(in MemoryBudgets budgets) =>
        RewriteBudgetBytes is { } explicitBytes && explicitBytes > 0 ? explicitBytes : budgets.TraceMergeBytes;

    /// <inheritdoc cref="ExemplarsPerMetric"/>
    public int EffectiveExemplarsPerMetric => ExemplarsPerMetricFor(MemoryBudgets.Current());

    /// <inheritdoc cref="ExemplarsPerMetric"/>
    public int ExemplarsPerMetricFor(in MemoryBudgets budgets)
    {
        // THE DEEPEST RING HALF THE TIER CAN HOLD AT ALL — one ring, nothing beside it. It is
        // the ceiling on BOTH branches below, because <see cref="MaxExemplarMetricsFor"/> clamps
        // the ring count to at least 1: at a depth past this there is no count left to buy it
        // out of, and the product escapes the budget outright. long, because an operator-set
        // depth times ExemplarBytes overflows int well before it stops being affordable.
        long deepestAffordable = Math.Max(1, HotTierBytesFor(in budgets) / 2 / ExemplarBytes);

        // An explicit depth wins up to that ceiling and not past it. ExemplarsPerMetric = 50 000
        // on a 4 MB tier used to be honoured whole: 1 ring x 50 000 x 208 B = 10.4 MB of
        // permanently resident heap — never pruned, aged out, shed or counted — against a 2 MB
        // budget, which was the one way left to spend more than the derivation names.
        if (ExemplarsPerMetric is { } explicitCount && explicitCount > 0)
            return (int)Math.Min(explicitCount, deepestAffordable);

        // MaxExemplarMetrics, not a smaller "actually active" guess: the divisor has to be the
        // number of rings the engine will let exist, or the budget bounds nothing. long, because
        // at a raised cap the product overflows int before the clamp gets a chance.
        long rings   = Math.Max(1, MaxExemplarMetrics);
        long perRing = HotTierBytesFor(in budgets) / 2 / (ExemplarBytes * rings);

        // The 64-slot floor is a floor on what is WORTH keeping, not a licence to exceed the
        // budget: on a tier too small to hold even one ring of 64 it gives way to the ceiling.
        return (int)Math.Min(Math.Clamp(perRing, MinExemplarsPerMetric, MaxExemplarsPerMetricCap),
                             deepestAffordable);
    }

    /// <inheritdoc cref="MaxExemplarMetricsFor"/>
    public int EffectiveMaxExemplarMetrics => MaxExemplarMetricsFor(MemoryBudgets.Current());

    /// <summary>
    /// HOW MANY RINGS THE ENGINE WILL ACTUALLY LET EXIST — <see cref="MaxExemplarMetrics"/>, or
    /// as many as the budget can afford at the depth <see cref="ExemplarsPerMetricFor"/> settled
    /// on, whichever is smaller.
    ///
    /// <para>The two knobs MULTIPLY, and only their product is memory. Spending the budget on
    /// depth alone stops bounding anything the moment the depth hits its 64-slot floor: past
    /// there every further ring is 64 x <see cref="ExemplarBytes"/> = 13 KB of permanently
    /// resident heap that nothing prunes, ages out, sheds or even counts, and the cap is
    /// operator-settable. So the leftover goes on the count. While the DERIVED depth is in force
    /// this returns <see cref="MaxExemplarMetrics"/> unchanged and nothing moves: the derivation
    /// divided the budget by that very count, so it is affordable by construction, and only past
    /// the floor, where the depth can give way no further, does the count begin to.</para>
    ///
    /// <para><b>An explicit <see cref="ExemplarsPerMetric"/> moves the count immediately, at any
    /// tier size — there is no floor point to reach first.</b> The depth was chosen rather than
    /// derived, so the budget is divided by IT and the ring count is whatever is left over:
    /// 1 000 slots on the 512 MB stand's 19.2 MB tier admits 48 rings, not the 256 the cap says,
    /// and names past the 48th are refused their exemplars exactly as they are past the cap. An
    /// operator who sets a depth is therefore setting both knobs — the budget is a quantity of
    /// BYTES, and asking for deeper rings on a tier that cannot hold more of them is asking for
    /// fewer of them. Lower the depth, or raise <see cref="HotTierBytes"/>, to get the count
    /// back. (Past the point where even ONE ring of that depth would not fit,
    /// <see cref="ExemplarsPerMetricFor"/> lowers the depth instead: the count stops at one.)
    /// </para>
    /// </summary>
    public int MaxExemplarMetricsFor(in MemoryBudgets budgets)
    {
        long rings      = Math.Max(1, MaxExemplarMetrics);
        long perRing    = ExemplarsPerMetricFor(in budgets);
        long affordable = HotTierBytesFor(in budgets) / 2 / (perRing * ExemplarBytes);
        return (int)Math.Clamp(affordable, 1, rings);
    }
}

/// <summary>
/// Top-level server configuration.
/// </summary>
public sealed class ServerOptions
{
    public NodeId           NodeId           { get; init; } = NodeId.Local;
    public string           DataDirectory    { get; init; } = "data";
    public HotTierOptions   HotTier          { get; init; } = new();
    public QueryOptions     Query            { get; init; } = new();
    public LiveTailOptions  LiveTail         { get; init; } = new();
    public IndexingOptions  Indexing         { get; init; } = new();
    public IngestionOptions Ingestion        { get; init; } = new();
    public RetentionConfig  Retention        { get; init; } = new();
    public UpdatesOptions   Updates          { get; init; } = new();
    public LoggingOptions   Logging          { get; init; } = new();
    public TracesOptions    Traces           { get; init; } = new();
    public MetricsOptions   Metrics          { get; init; } = new();
    public int              HttpPort         { get; init; } = 5341;

    /// <summary>
    /// URL prefix this server is served under — <c>"/ameto"</c> for a deployment reachable at
    /// <c>https://host/ameto</c>. Blank (the default) serves everything at the root, exactly
    /// as before.
    ///
    /// <para>This is applied at <b>runtime</b>, not baked into the client build: the SPA's
    /// <c>&lt;base href&gt;</c> is rewritten as index.html is served, so one build and one
    /// container image work under any prefix. It used to be an <c>ng build --base-href</c>
    /// flag in the Dockerfile, which meant the image and the Windows installer of the same
    /// version disagreed about where they were hosted.</para>
    ///
    /// <para>Accepts <c>ameto</c>, <c>/ameto</c> and <c>/ameto/</c> alike; see
    /// <see cref="UrlBasePath"/> for what is refused and why. Bound once at startup, so a
    /// change needs a restart.</para>
    ///
    /// <para>The prefix is <b>additive</b>: every path keeps answering at the root as well,
    /// because that is what <c>UsePathBase</c> does — a request that does not start with the
    /// prefix is passed through untouched. That is deliberate and load-bearing: the container
    /// health check and any OTLP agent already pointed at the bare address keep working.</para>
    /// </summary>
    public string           BasePath         { get; init; } = "";

    public string           SslCertPath      { get; init; } = "";
    public string           SslCertPassword  { get; init; } = "";

    /// <summary>
    /// Port for OTLP over gRPC — 4317 is the convention. <b>0 disables it</b>, which is the
    /// default: gRPC needs HTTP/2, and without TLS there is no ALPN to negotiate it, so a
    /// plaintext listener has to be told to speak HTTP/2 and then speaks nothing else. That
    /// cannot be the main port — no browser does HTTP/2 without TLS, so the UI, every /api call,
    /// the SSE tail and the container health check would all stop working on it. A second
    /// listener is therefore the only shape this can take, and opening one on every existing
    /// install because the binary was upgraded is not a decision to make on the operator's
    /// behalf. Set it to 4317 to accept collectors.
    /// </summary>
    public int              OtlpGrpcPort     { get; init; }

    /// <summary>
    /// Trust X-Forwarded-Proto/Host/For from a reverse proxy (nginx, traefik).
    /// Required for correct OAuth redirect URIs and generated links when TLS
    /// terminates on the proxy and Kestrel itself serves plain HTTP. Enable
    /// only when the server is reachable exclusively through that proxy —
    /// with it on, any client can spoof its scheme/host via headers.
    /// Default: false.
    /// </summary>
    public bool             TrustForwardedHeaders { get; init; } = false;

    /// <summary>
    /// IPs of the reverse proxies whose forwarded headers are trusted. When set
    /// (with <see cref="TrustForwardedHeaders"/>), only these sources may spoof
    /// scheme/host/for — far safer than trusting every client. Empty keeps the
    /// legacy "trust any proxy" behaviour (a startup warning is logged).
    /// </summary>
    public string[]         KnownProxies { get; init; } = [];

    /// <summary>
    /// System-wide RAM utilisation target (0–100 %).
    /// When the OS memory load exceeds this threshold the storage engine will
    /// flush the hot tier to disk, releasing the in-memory write buffer.
    /// Default: 85.
    /// </summary>
    public int              RamTargetPercent { get; init; } = 85;
}
