using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using CoreLogLevel = Ameto.Core.LogLevel;

namespace Ameto.Storage;

/// <summary>
/// What an administrator set for the disk space of logs: a size the log files are kept under and
/// the free space the disk is kept at. Off by default; the two sizes are kept while it is off.
/// </summary>
public sealed record StorageLimitSettings(bool Enabled, long MaxLogBytes, long MinFreeBytes)
{
    /// <summary>The least size a limit that is on may ask for: below it the limit asks for less than one flush writes.</summary>
    public const long MinMaxLogBytes = 1L << 20;

    /// <summary>The most either size may be: a pebibyte, far past any disk and far short of an overflow.</summary>
    public const long MaxBytes = 1L << 50;

    public static StorageLimitSettings Default { get; } = new(false, 0, 0);

    /// <summary>
    /// The wire name of the first field no limit can have, or <c>null</c>. A limit that is off may
    /// carry no size yet; one that is on has to say how much the logs may take.
    /// </summary>
    public string? FirstInvalidField()
    {
        if (MaxLogBytes < 0 || MaxLogBytes > MaxBytes) return "maxLogBytes";
        if (Enabled && MaxLogBytes < MinMaxLogBytes)   return "maxLogBytes";
        if (MinFreeBytes < 0 || MinFreeBytes > MaxBytes) return "minFreeBytes";
        return null;
    }
}

/// <summary>
/// Why the limit could not be kept at a pass: no file left may be removed for it, or — the free
/// space alone — the disk has not given back what was removed.
/// </summary>
/// <param name="Size">Whether the size is what is passed; otherwise the free space is what is short.</param>
/// <param name="LeftLogBytes">The log files left after every file older than a day was removed.</param>
/// <param name="FreeBytes">The free space of the disk after that; -1 when the disk cannot say.</param>
/// <param name="OnlyLastDay">
/// Whether what is left is the last day's events and nothing else. Not so when a file is kept for
/// its newest events with older ones in it, or damaged files set aside take part of the size.
/// </param>
/// <param name="UnfreedBytes">
/// The log files removed for the free space at earlier passes that the disk has not given back:
/// held open by a program, or kept by a snapshot of the volume. 0 when it owes none.
/// </param>
public sealed record StorageLimitUnkept(
    DateTimeOffset At, bool Size, long LeftLogBytes, long FreeBytes, bool OnlyLastDay, long UnfreedBytes = 0);

/// <summary>What the limit has done so far.</summary>
/// <param name="CutTicks">
/// By level (<see cref="CoreLogLevel"/> as the index): the newest timestamp of a file of that level the
/// limit removed, or 0. Events of the level up to it are gone before their term.
/// </param>
/// <param name="UnfreedBytes">What the engine counts as owed by the disk (<see cref="StorageEngine.RestoreStorageLimitUnfreed"/>).</param>
/// <param name="UnfreedBase">The free space that is counted over.</param>
public sealed record StorageLimitState(
    DateTimeOffset? LastRemovalAt, int LastRemovalFiles, long LastRemovalBytes,
    IReadOnlyList<long> CutTicks, StorageLimitUnkept? Unkept, long UnfreedBytes = 0, long UnfreedBase = 0)
{
    public const int Levels = 6;

    public static StorageLimitState None { get; } = new(null, 0, 0, new long[Levels], null);
}

/// <summary>One pass of the limit: what it measured and what it removed.</summary>
/// <param name="LogBytes">The log files before the pass removed anything for the limit.</param>
/// <param name="FreeBytes">The free space of the disk then; -1 when the disk could not say.</param>
/// <param name="CutTicks">By level, the newest timestamp among the files this pass removed, or 0.</param>
/// <param name="UnfreedBytes">After the pass: what was removed for the free space and the disk has not given back.</param>
/// <param name="UnfreedBase">The free space that is counted over.</param>
public sealed record StorageLimitRun(
    DateTimeOffset RanAt, bool Enabled, long LogBytes, long FreeBytes,
    int RemovedFiles, long RemovedBytes, IReadOnlyList<long> CutTicks, StorageLimitUnkept? Unkept,
    long UnfreedBytes = 0, long UnfreedBase = 0)
{
    public static StorageLimitRun Off(DateTimeOffset at) => new(at, false, 0, -1, 0, 0, new long[StorageLimitState.Levels], null);
}

/// <summary>What a pass would remove for a limit, were it the one in force now; nothing is removed to find it out.</summary>
/// <param name="Files">The log files that would go.</param>
/// <param name="Bytes">What they take.</param>
/// <param name="NewestTicks">The newest event among them, or 0 when none goes: the events up to it would be gone.</param>
/// <param name="Unkept">
/// What the limit would still not be kept by with every file older than a day removed, as a pass
/// says it; null when the limit would hold.
/// </param>
public sealed record StorageLimitPlan(int Files, long Bytes, long NewestTicks, StorageLimitUnkept? Unkept)
{
    public static StorageLimitPlan Nothing { get; } = new(0, 0, 0, null);
}

/// <summary>
/// Keeps the storage limit and what it has done in the shared <c>Ameto.db</c> (table
/// <c>storage_limit</c>, a name and a number a row). Like <see cref="RetentionStore"/> it holds
/// nothing open: read once at construction, written when an administrator saves or a pass removes
/// something, over a connection that is not pooled.
/// </summary>
public sealed class StorageLimitStore
{
    private readonly string                     _connStr;
    private readonly ILogger<StorageLimitStore> _logger;
    private readonly object                     _lock = new();
    private volatile StorageLimitSettings       _settings = StorageLimitSettings.Default;
    private volatile StorageLimitState          _state    = StorageLimitState.None;
    private bool                                _unsaved;   // under _lock: the last write failed

    public StorageLimitStore(ServerOptions options, ILogger<StorageLimitStore> logger)
    {
        _logger  = logger;
        _connStr = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDirectory, "Ameto.db"),
            Pooling    = false,
        }.ToString();

        // Read only: a database that never had a limit gets its table when one is first saved, so
        // a start writes nothing here and asks no write lock of a file other stores write to.
        try
        {
            using var conn = OpenConn();
            if (!TableExists(conn)) return;
            var rows = Load(conn);
            var read = new StorageLimitSettings(
                rows.GetValueOrDefault("enabled") != 0,
                rows.GetValueOrDefault("max_log_bytes"),
                rows.GetValueOrDefault("min_free_bytes"));
            if (read.FirstInvalidField() is { } field)
            {
                // What a hand-edited database held: the limit is not applied rather than applied wrong.
                _logger.LogWarning(
                    "The storage limit in the database has {Field} out of range and is off until it is saved again", field);
                read = read with { Enabled = false, MaxLogBytes = Clamp(read.MaxLogBytes), MinFreeBytes = Clamp(read.MinFreeBytes) };
            }
            _settings = read;

            var cut = new long[StorageLimitState.Levels];
            for (int i = 0; i < cut.Length; i++) cut[i] = rows.GetValueOrDefault("cut_" + i);
            long lastAt   = rows.GetValueOrDefault("last_at");
            long unkeptAt = rows.GetValueOrDefault("unkept_at");
            _state = new StorageLimitState(
                lastAt > 0 ? new DateTimeOffset(lastAt, TimeSpan.Zero) : null,
                (int)Math.Clamp(rows.GetValueOrDefault("last_files"), 0, int.MaxValue),
                Math.Max(0, rows.GetValueOrDefault("last_bytes")),
                cut,
                unkeptAt > 0
                    ? new StorageLimitUnkept(new DateTimeOffset(unkeptAt, TimeSpan.Zero), rows.GetValueOrDefault("unkept_size") != 0,
                                             rows.GetValueOrDefault("unkept_left_bytes"), rows.GetValueOrDefault("unkept_free_bytes"),
                                             rows.GetValueOrDefault("unkept_only_last_day") != 0,
                                             Clamp(rows.GetValueOrDefault("unkept_unfreed_bytes")))
                    : null,
                Clamp(rows.GetValueOrDefault("unfreed_bytes")),
                Math.Max(0, rows.GetValueOrDefault("unfreed_base")));
        }
        catch (Exception ex) when (ex is SqliteException or ArgumentOutOfRangeException)
        {
            // A limit that cannot be read is off: the server keeps running and removes nothing for it.
            _logger.LogWarning(ex, "The storage limit could not be read from the database and is off");
        }

        static long Clamp(long bytes) => Math.Clamp(bytes, 0, StorageLimitSettings.MaxBytes);
    }

    public StorageLimitSettings Get() => _settings;

    public StorageLimitState GetState() => _state;

    /// <summary>
    /// Saves the limit. One that names an impossible size is refused whole, with an
    /// <see cref="ArgumentOutOfRangeException"/> whose <c>ParamName</c> is the field's wire name.
    /// A limit that was changed forgets that it could not be kept: that was said of the limit as it
    /// was, and whether this one can be is the next pass's to find out — within a minute while it is
    /// passed. One switched off forgets what the disk owes as well: nothing is being kept any more.
    /// </summary>
    public void Set(StorageLimitSettings settings)
    {
        if (settings.FirstInvalidField() is { } field)
            throw new ArgumentOutOfRangeException(field, $"{field} is out of range");

        lock (_lock)
        {
            if (settings != _settings) _state = _state with { Unkept = null };
            if (!settings.Enabled) _state = _state with { UnfreedBytes = 0, UnfreedBase = 0 };
            _settings = settings;
            Persist();
        }
    }

    /// <summary>
    /// Takes in what a pass did: a removal becomes the last one and moves the levels' cuts forward;
    /// whether the limit could be kept is as this pass found it — unless the limit was switched off
    /// while the pass ran, and then nothing is being kept.
    /// </summary>
    public void Apply(StorageLimitRun run)
    {
        lock (_lock)
        {
            if (!_settings.Enabled) run = run with { Unkept = null, UnfreedBytes = 0, UnfreedBase = 0 };
            var before = _state;
            var next   = before;
            if (run.RemovedFiles > 0)
            {
                var cut = new long[StorageLimitState.Levels];
                for (int i = 0; i < cut.Length; i++) cut[i] = Math.Max(before.CutTicks[i], run.CutTicks[i]);
                next = next with { LastRemovalAt = run.RanAt, LastRemovalFiles = run.RemovedFiles, LastRemovalBytes = run.RemovedBytes, CutTicks = cut };
            }
            // The sizes of a limit that still cannot be kept move with every pass; the moment it
            // began does not, so the page can say since when.
            var unkept = run.Unkept is not null && before.Unkept is not null ? run.Unkept with { At = before.Unkept.At } : run.Unkept;
            next = next with { Unkept = unkept, UnfreedBytes = run.UnfreedBytes, UnfreedBase = run.UnfreedBase };
            // Nothing new is written once — unless the last write failed: a limit saved to a disk
            // too full to take it is in force from memory, and is saved here once there is room.
            if (Same(next, before) && !_unsaved) return;
            _state = next;
            Persist();
        }

        static bool Same(StorageLimitState a, StorageLimitState b) =>
            a.LastRemovalAt == b.LastRemovalAt && a.LastRemovalFiles == b.LastRemovalFiles && a.LastRemovalBytes == b.LastRemovalBytes
            && a.CutTicks.SequenceEqual(b.CutTicks) && a.Unkept == b.Unkept
            && a.UnfreedBytes == b.UnfreedBytes && a.UnfreedBase == b.UnfreedBase;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Under <see cref="_lock"/>. A write that fails is said and the limit goes on from memory; the
    /// next pass writes it again (<see cref="Apply"/>).
    /// </summary>
    private void Persist()
    {
        var s = _settings;
        var t = _state;
        try
        {
            using var conn = OpenConn();
            using var tx   = conn.BeginTransaction();
            using (var create = conn.CreateCommand())
            {
                create.Transaction = tx;
                create.CommandText = "CREATE TABLE IF NOT EXISTS storage_limit (name TEXT PRIMARY KEY, value INTEGER NOT NULL);";
                create.ExecuteNonQuery();
            }
            Put(conn, tx, "enabled",             s.Enabled ? 1 : 0);
            Put(conn, tx, "max_log_bytes",       s.MaxLogBytes);
            Put(conn, tx, "min_free_bytes",      s.MinFreeBytes);
            Put(conn, tx, "last_at",             t.LastRemovalAt?.UtcTicks ?? 0);
            Put(conn, tx, "last_files",          t.LastRemovalFiles);
            Put(conn, tx, "last_bytes",          t.LastRemovalBytes);
            for (int i = 0; i < StorageLimitState.Levels; i++) Put(conn, tx, "cut_" + i, t.CutTicks[i]);
            Put(conn, tx, "unkept_at",           t.Unkept?.At.UtcTicks ?? 0);
            Put(conn, tx, "unkept_size",         t.Unkept is { Size: true } ? 1 : 0);
            Put(conn, tx, "unkept_left_bytes",   t.Unkept?.LeftLogBytes ?? 0);
            Put(conn, tx, "unkept_free_bytes",   t.Unkept?.FreeBytes ?? 0);
            Put(conn, tx, "unkept_only_last_day", t.Unkept is { OnlyLastDay: true } ? 1 : 0);
            Put(conn, tx, "unkept_unfreed_bytes", t.Unkept?.UnfreedBytes ?? 0);
            Put(conn, tx, "unfreed_bytes",       t.UnfreedBytes);
            Put(conn, tx, "unfreed_base",        t.UnfreedBase);
            tx.Commit();
            _unsaved = false;
        }
        catch (Exception ex)
        {
            _unsaved = true;
            _logger.LogError(ex, "Failed to persist the storage limit; it is in force until a restart and is written again at the next pass");
        }

        static void Put(SqliteConnection conn, SqliteTransaction tx, string name, long value)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO storage_limit (name, value) VALUES (@n, @v)
                ON CONFLICT(name) DO UPDATE SET value = excluded.value
                """;
            cmd.Parameters.AddWithValue("@n", name);
            cmd.Parameters.AddWithValue("@v", value);
            cmd.ExecuteNonQuery();
        }
    }

    private static bool TableExists(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'storage_limit'";
        return cmd.ExecuteScalar() is not null;
    }

    private static Dictionary<string, long> Load(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, value FROM storage_limit";
        using var r = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (r.Read()) rows[r.GetString(0)] = r.GetInt64(1);
        return rows;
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
