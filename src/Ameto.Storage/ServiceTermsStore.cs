using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using CoreLogLevel = Ameto.Core.LogLevel;

namespace Ameto.Storage;

/// <summary>
/// One service's own retention terms: the days its log events of a level are kept, and
/// <c>null</c> where the level's own term — the retention policy's — is used.
/// </summary>
// A cell the table does not have — a misspelt "warningDay" — is refused, not read as an empty one:
// an empty cell is the level's term, which may be the shorter, and a shorter term removes events.
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record ServiceTermsRow(
    string Service,
    int? VerboseDays     = null,
    int? DebugDays       = null,
    int? InformationDays = null,
    int? WarningDays     = null,
    int? ErrorDays       = null,
    int? FatalDays       = null)
{
    /// <summary>The wire names of the six cells, by level.</summary>
    internal static readonly string[] Fields =
        ["verboseDays", "debugDays", "informationDays", "warningDays", "errorDays", "fatalDays"];

    /// <summary>The service's own days at a level; <c>null</c> for an empty cell, and for a level no cell names.</summary>
    public int? DaysOf(CoreLogLevel level) => level switch
    {
        CoreLogLevel.Verbose     => VerboseDays,
        CoreLogLevel.Debug       => DebugDays,
        CoreLogLevel.Information => InformationDays,
        CoreLogLevel.Warning     => WarningDays,
        CoreLogLevel.Error       => ErrorDays,
        CoreLogLevel.Fatal       => FatalDays,
        _                        => null,
    };

    internal ServiceTermsRow With(CoreLogLevel level, int? days) => level switch
    {
        CoreLogLevel.Verbose     => this with { VerboseDays = days },
        CoreLogLevel.Debug       => this with { DebugDays = days },
        CoreLogLevel.Information => this with { InformationDays = days },
        CoreLogLevel.Warning     => this with { WarningDays = days },
        CoreLogLevel.Error       => this with { ErrorDays = days },
        CoreLogLevel.Fatal       => this with { FatalDays = days },
        _                        => this,
    };
}

/// <summary>
/// The terms of every listed service, as one value that never changes: what a retention pass
/// reads once and judges every file by.
/// </summary>
public sealed class ServiceTerms
{
    /// <summary>The levels a term is set for: <see cref="CoreLogLevel.Verbose"/> … <see cref="CoreLogLevel.Fatal"/>.</summary>
    public const int Levels = 6;

    /// <summary>The most services a table may list.</summary>
    public const int MaxServices = 1_000;

    /// <summary>The longest service name, in UTF-8 bytes: what a segment's counts section names a service by.</summary>
    public const int MaxServiceBytes = 1_024;

    /// <summary>No service has a term of its own.</summary>
    public static ServiceTerms None { get; } = new([]);

    /// <summary>
    /// The terms could not be read: which service keeps its events for longer than its level does is
    /// not known, so nothing is removed for a term until they are saved again.
    /// </summary>
    public static ServiceTerms Unreadable { get; } = new([]) { IsUnreadable = true };

    private readonly Dictionary<string, ServiceTermsRow> _byService;
    private readonly Dictionary<string, ServiceTermsRow>.AlternateLookup<ReadOnlySpan<char>> _byChars;

    public ServiceTerms(IReadOnlyList<ServiceTermsRow> rows)
    {
        Rows       = rows;
        _byService = new Dictionary<string, ServiceTermsRow>(rows.Count, StringComparer.Ordinal);
        _byChars   = _byService.GetAlternateLookup<ReadOnlySpan<char>>();
        bool any = false;
        foreach (var row in rows)
        {
            _byService[row.Service] = row;
            for (int level = 0; level < Levels && !any; level++)
                any = row.DaysOf((CoreLogLevel)level) is not null;
        }
        HasOwnTerms = any;
    }

    /// <summary>The rows as they were saved, in their order.</summary>
    public IReadOnlyList<ServiceTermsRow> Rows { get; }

    /// <summary>Whether any service has a term of its own at any level. False: every file goes by its level alone.</summary>
    public bool HasOwnTerms { get; }

    /// <summary>See <see cref="Unreadable"/>.</summary>
    public bool IsUnreadable { get; private init; }

    /// <summary>The service's own days at a level, or <c>null</c>: not listed, or its cell is empty.</summary>
    public int? OwnDays(string? service, CoreLogLevel level) =>
        service is not null && _byService.TryGetValue(service, out var row) ? row.DaysOf(level) : null;

    /// <summary>
    /// The listed service a name in UTF-8 is — the table's own string for it — or <c>null</c>: not
    /// listed. Nothing is allocated: a segment's summary names every service it holds, a store's
    /// files name them ten thousand times over, and the table lists few of them.
    /// </summary>
    internal string? ListedName(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.Length > MaxServiceBytes || _byService.Count == 0) return null;
        Span<char> chars = stackalloc char[MaxServiceBytes];   // a char a byte at the most
        return System.Text.Unicode.Utf8.ToUtf16(utf8, chars, out _, out int written) == System.Buffers.OperationStatus.Done
            && _byChars.TryGetValue(chars[..written], out var row)
            ? row.Service
            : null;
    }

    /// <summary>How long an event of the service and the level is kept: the service's own term, else the level's.</summary>
    public TimeSpan TermOf(string? service, CoreLogLevel level, RetentionPolicy policy) =>
        OwnDays(service, level) is int days ? RetentionMath.TtlOf(days) : policy.GetTtl(level);

    /// <summary>
    /// What is wrong with a table somebody sends, as the field's wire path and a sentence, or
    /// <c>null</c> when it may be saved.
    /// </summary>
    public static (string Field, string Error)? FirstInvalid(IReadOnlyList<ServiceTermsRow>? rows)
    {
        if (rows is null) return ("services", "services must be a list");
        if (rows.Count > MaxServices)
            return ("services", $"services must list at most {MaxServices} services");

        var seen = new HashSet<string>(rows.Count, StringComparer.Ordinal);
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null) return ($"services[{i}]", "a service must be an object");
            if (!IsServiceName(row.Service))
                return ($"services[{i}].service",
                        $"service must be a name of 1 to {MaxServiceBytes} bytes with no control character");
            if (!seen.Add(row.Service))
                return ($"services[{i}].service", $"service '{row.Service}' is listed twice");
            for (int level = 0; level < Levels; level++)
                if (row.DaysOf((CoreLogLevel)level) is int days && !RetentionMath.IsValidDays(days))
                    return ($"services[{i}].{ServiceTermsRow.Fields[level]}",
                            $"{ServiceTermsRow.Fields[level]} of '{row.Service}' must be between " +
                            $"{RetentionMath.MinDays} and {RetentionMath.MaxDays} days, or empty");
        }
        return null;
    }

    /// <summary>A name an event's service can have: not empty, not padded, no control character, within the byte bound.</summary>
    internal static bool IsServiceName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxServiceBytes) return false;
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1])) return false;
        foreach (char c in name)
            if (char.IsControl(c)) return false;
        return Encoding.UTF8.GetByteCount(name) <= MaxServiceBytes;
    }
}

/// <summary>
/// A save made over a table that could not be read when it was shown, and can be read now. Nothing
/// was saved: the table read is the terms in force, and whoever saved has yet to see it.
/// </summary>
public sealed class ServiceTermsReadAgainException()
    : InvalidOperationException("The retention terms of services can be read from the database again; a save made without them is refused");

/// <summary>
/// Persists the retention terms of services in the shared <c>Ameto.db</c> (table
/// <c>service_terms</c>): a row a service, a column a level, NULL for an empty cell.
///
/// <para>Holds nothing open, as <see cref="RetentionStore"/> does and for its reasons: read once at
/// construction, written when an administrator saves the table, on a connection that is not
/// pooled. A read that failed is made again when the terms are asked for, until one succeeds
/// (<see cref="Get"/>).</para>
///
/// <para><b>A table that is wrong does not stop the server, and does not shorten a term.</b> A
/// cell outside the bounds is read as the longest term there is — what it was meant to be is not
/// known, and a term taken as shorter than it was removes events for good — and a name no service
/// can have is left out, each with a Warning. A table that cannot be read at all gives <see cref="ServiceTerms.Unreadable"/>: with
/// it nothing is removed for a term, because a service whose term is longer than its level's can
/// no longer be told from the rest. Saving the table again writes it anew, whatever was there —
/// unless it can be read by then: what stopped the read may have been the moment's, a database
/// another process held, and a save made over a table nobody was shown would wipe its terms. That
/// save is refused (<see cref="ServiceTermsReadAgainException"/>) and the table read is in force.</para>
/// </summary>
public sealed class ServiceTermsStore
{
    private static readonly string[] Columns = ["verbose", "debug", "information", "warning", "error", "fatal"];

    private readonly string                     _connStr;
    private readonly ILogger<ServiceTermsStore> _logger;
    private readonly object                     _lock = new();
    private volatile ServiceTerms               _current;
    private long                                _readFailedAt;   // Environment.TickCount64 of the last read that failed

    /// <summary>How often a table that could not be read is read again, when the terms are asked for.</summary>
    internal TimeSpan RereadEvery = TimeSpan.FromSeconds(30);

    public ServiceTermsStore(ServerOptions options, ILogger<ServiceTermsStore> logger)
    {
        _logger  = logger;
        _connStr = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDirectory, "Ameto.db"),
            Pooling    = false,
        }.ToString();
        _current = Load();
    }

    /// <summary>
    /// The terms as last read or saved. A table that could not be read is read again here, at most
    /// once in <see cref="RereadEvery"/>: until it is read no log event is removed for its term, and
    /// what stopped the read at startup may be gone.
    /// </summary>
    public ServiceTerms Get()
    {
        var current = _current;
        if (!current.IsUnreadable || !RereadDue()) return current;
        lock (_lock)
        {
            if (_current.IsUnreadable && RereadDue() && Load(again: true) is { IsUnreadable: false } read)
                TakeReadAgain(read);
            return _current;
        }
    }

    private bool RereadDue() =>
        Environment.TickCount64 - Volatile.Read(ref _readFailedAt) >= (long)RereadEvery.TotalMilliseconds;

    /// <summary>Under the lock: the table reads again, and is the terms in force.</summary>
    private void TakeReadAgain(ServiceTerms read)
    {
        _current = read;
        _logger.LogInformation(
            "The retention terms of services were read from the database: {Count} service(s). Log events are removed " +
            "for their terms again", read.Rows.Count);
    }

    /// <summary>
    /// Replaces the whole table. A table that may not be saved (<see cref="ServiceTerms.FirstInvalid"/>)
    /// is refused whole with an <see cref="ArgumentException"/> whose <c>ParamName</c> is the field's
    /// wire path; one that could not be written throws what the database threw, and the terms in
    /// force stay the ones before. A save over a table that could not be read, and can be by now,
    /// throws <see cref="ServiceTermsReadAgainException"/> and saves nothing.
    /// </summary>
    public void Set(IReadOnlyList<ServiceTermsRow> rows)
    {
        if (ServiceTerms.FirstInvalid(rows) is { } invalid)
            throw new ArgumentException(invalid.Error, invalid.Field);

        var terms = new ServiceTerms([.. rows]);
        lock (_lock)
        {
            // Whoever saves over an unreadable table was shown an empty one. If the table reads
            // now, their save would replace terms they never saw — a longer one among them, and
            // its service's events would go by the level's term. Not throttled: this is the save.
            if (_current.IsUnreadable && Load(again: true) is { IsUnreadable: false } read)
            {
                TakeReadAgain(read);
                throw new ServiceTermsReadAgainException();
            }

            using var conn = OpenConn();
            using var tx   = conn.BeginTransaction();
            // Dropped and made again, not emptied: a table of another shape — what "cannot be
            // read" was — is healed by the save that follows it.
            Execute(conn, tx, "DROP TABLE IF EXISTS service_terms");
            Execute(conn, tx, """
                CREATE TABLE service_terms (
                    service     TEXT PRIMARY KEY,
                    position    INTEGER NOT NULL,
                    verbose     INTEGER,
                    debug       INTEGER,
                    information INTEGER,
                    warning     INTEGER,
                    error       INTEGER,
                    fatal       INTEGER
                )
                """);
            for (int i = 0; i < terms.Rows.Count; i++)
            {
                var row = terms.Rows[i];
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO service_terms (service, position, verbose, debug, information, warning, error, fatal)
                    VALUES (@s, @p, @l0, @l1, @l2, @l3, @l4, @l5)
                    """;
                cmd.Parameters.AddWithValue("@s", row.Service);
                cmd.Parameters.AddWithValue("@p", i);
                for (int level = 0; level < ServiceTerms.Levels; level++)
                    cmd.Parameters.AddWithValue("@l" + level, (object?)row.DaysOf((CoreLogLevel)level) ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            _current = terms;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────

    /// <param name="again">A read after one that failed: a failure is not said at Warning a second time.</param>
    private ServiceTerms Load(bool again = false)
    {
        try
        {
            using var conn = OpenConn();
            using (var exists = conn.CreateCommand())
            {
                exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'service_terms'";
                if (exists.ExecuteScalar() is null) return ServiceTerms.None;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT service, verbose, debug, information, warning, error, fatal FROM service_terms ORDER BY position, service";
            using var r = cmd.ExecuteReader();

            var rows = new List<ServiceTermsRow>();
            int left = 0;
            while (r.Read())
            {
                string? service = r.IsDBNull(0) ? null : r.GetValue(0) as string;
                if (!ServiceTerms.IsServiceName(service) || rows.Count >= ServiceTerms.MaxServices)
                {
                    left++;
                    continue;
                }
                var row = new ServiceTermsRow(service!);
                for (int level = 0; level < ServiceTerms.Levels; level++)
                {
                    if (r.IsDBNull(1 + level)) continue;
                    // As it is stored, not as it converts: '30d' reads as 30 and 2.9 as 2 when asked
                    // for as a number, and neither is a term anybody saved.
                    object cell = r.GetValue(1 + level);
                    if (cell is long days && days >= RetentionMath.MinDays && days <= RetentionMath.MaxDays)
                        row = row.With((CoreLogLevel)level, (int)days);
                    else
                    {
                        row = row.With((CoreLogLevel)level, RetentionMath.MaxDays);
                        _logger.LogWarning(
                            "The retention term of service {Service} for {Level} in the database, {Cell}, is not a whole number of " +
                            "days within {Min}…{Max}: its events of that level are kept for {Max} days, the longest term, until the " +
                            "table is saved again in Settings → Retention",
                            service, (CoreLogLevel)level, cell, RetentionMath.MinDays, RetentionMath.MaxDays, RetentionMath.MaxDays);
                    }
                }
                rows.Add(row);
            }
            if (left > 0)
                _logger.LogWarning(
                    "{Count} row(s) of the retention terms of services in the database name no service, or come after " +
                    "the {Max} a table may list, and are not used", left, ServiceTerms.MaxServices);
            return rows.Count == 0 ? ServiceTerms.None : new ServiceTerms(rows);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or InvalidCastException or FormatException)
        {
            Volatile.Write(ref _readFailedAt, Environment.TickCount64);
            if (again)
            {
                _logger.LogDebug(ex, "The retention terms of services still cannot be read from the database");
                return ServiceTerms.Unreadable;
            }
            _logger.LogWarning(ex,
                "The retention terms of services could not be read from the database. Until they are saved again in " +
                "Settings → Retention, no log event is removed for its term: a service that keeps its events for " +
                "longer than its level does cannot be told from the rest");
            return ServiceTerms.Unreadable;
        }
    }

    private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenConn()
    {
        var conn = new SqliteConnection(_connStr);
        try
        {
            conn.Open();
            using var wal = conn.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            // Unpooled, a connection nobody disposes keeps the file open until a finalizer runs.
            conn.Dispose();
            throw;
        }
    }
}
