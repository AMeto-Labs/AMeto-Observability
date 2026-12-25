using Microsoft.Data.Sqlite;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>How a deletion of log events by a filter stands.</summary>
public enum LogDeletionState
{
    /// <summary>Its events are hidden, and the files that hold them are being written again without them.</summary>
    Running = 0,

    /// <summary>Every file that held its events has been written again without them, or has gone.</summary>
    Done = 1,

    /// <summary>
    /// Some files could not be written again — damaged, too large for the memory a rewrite may
    /// take, or holding another number of matching events than was shown. Their events stay
    /// hidden for as long as the files are there, and go with them.
    /// </summary>
    Incomplete = 2,

    /// <summary>
    /// Its filter could not be read after a restart, so nothing says which events it hid: what it
    /// had not removed by then is shown again and stays.
    /// </summary>
    Stopped = 3,
}

/// <summary>One deletion of log events by a filter: what was asked, by whom, and how far it is.</summary>
/// <param name="FromTicks">The first tick of the range, inclusive.</param>
/// <param name="ToTicks">The last tick of the range, inclusive.</param>
/// <param name="AllStored">The range was asked as everything stored: said so where the range is shown.</param>
/// <param name="Events">The events shown to whoever confirmed it, and typed by them.</param>
/// <param name="FilesTotal">The files that held them.</param>
/// <param name="FilesDone">Of those, the ones written again without them, or gone.</param>
/// <param name="FilesLeft">Of those, the ones that could not be written again.</param>
public sealed record LogDeletion(
    long Id, DateTimeOffset At, string User, string Filter, long FromTicks, long ToTicks, bool AllStored,
    long Events, int FilesTotal, int FilesDone, int FilesLeft, LogDeletionState State, DateTimeOffset? FinishedAt);

/// <summary>
/// A segment file a deletion holds, named so that it cannot be taken for another: a file's key is
/// its node and number, and what a file of that key holds is said by the rest. A file written again
/// has another number; one that only moved keeps every field here.
/// </summary>
/// <param name="Matches">The rows of the file the deletion's filter matches in its range, as counted when it was shown.</param>
public readonly record struct HeldFile(SegmentKey Key, uint Events, long MinTicks, long MaxTicks, long Bytes, long Matches)
{
    public static HeldFile Of(SegmentInfo seg, long matches) =>
        new(SegmentKey.Of(seg), seg.EventCount, seg.MinTimestampTicks, seg.MaxTimestampTicks, seg.CompressedBytes, matches);

    /// <summary>Whether <paramref name="seg"/> is this file.</summary>
    public bool Is(SegmentInfo seg) =>
        Key.Equals(SegmentKey.Of(seg)) && seg.EventCount == Events && seg.MinTimestampTicks == MinTicks
        && seg.MaxTimestampTicks == MaxTicks && seg.CompressedBytes == Bytes;
}

/// <summary>A deletion that is not finished, with the files it still holds.</summary>
/// <param name="Pending">The files still to be written again.</param>
/// <param name="Left">The files that could not be, hidden for as long as they are there.</param>
public sealed record UnfinishedDeletion(LogDeletion Deletion, IReadOnlyList<HeldFile> Pending, IReadOnlyList<HeldFile> Left);

/// <summary>
/// The deletions of log events by a filter, in the server's database: each one's filter and range,
/// who confirmed it and when — the history the page shows — and, while it is not finished, the
/// files it holds. That list is what lets a restart go on where the server stopped, with the
/// events hidden again before anything is read.
///
/// <para>A deletion's progress is not a counter kept beside its files: it is how many of them are
/// still listed, so a write that failed half way leaves nothing that disagrees with itself.</para>
/// </summary>
public sealed class LogDeletionStore
{
    private readonly string _connStr;
    private readonly object _lock = new();
    private bool            _tablesMade;

    public LogDeletionStore(ServerOptions options)
    {
        _connStr = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDirectory, "Ameto.db"),
            Pooling    = false,
        }.ToString();
    }

    /// <summary>
    /// Records a deletion and the files it holds, in one transaction, and returns it with its id.
    /// Throws what the database threw: a deletion that is not recorded is not begun.
    /// </summary>
    public LogDeletion Begin(
        DateTimeOffset at, string user, string filter, long fromTicks, long toTicks, bool allStored,
        long events, IReadOnlyList<HeldFile> files)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            EnsureTables(conn);
            using var tx = conn.BeginTransaction();
            long id;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO log_deletions (created_ticks, user, filter, from_ticks, to_ticks, all_stored, events, files_total, state)
                    VALUES (@at, @user, @filter, @from, @to, @all, @events, @files, 0);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("@at", at.UtcTicks);
                cmd.Parameters.AddWithValue("@user", user);
                cmd.Parameters.AddWithValue("@filter", filter);
                cmd.Parameters.AddWithValue("@from", fromTicks);
                cmd.Parameters.AddWithValue("@to", toTicks);
                cmd.Parameters.AddWithValue("@all", allStored ? 1 : 0);
                cmd.Parameters.AddWithValue("@events", events);
                cmd.Parameters.AddWithValue("@files", files.Count);
                id = (long)cmd.ExecuteScalar()!;
            }
            foreach (var file in files)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO log_deletion_files (deletion_id, node, segment, events, min_ticks, max_ticks, bytes, matches, left_as_is)
                    VALUES (@id, @node, @segment, @events, @min, @max, @bytes, @matches, 0)
                    """;
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@node", (long)file.Key.Node.Value);
                cmd.Parameters.AddWithValue("@segment", unchecked((long)file.Key.Id.Value));
                cmd.Parameters.AddWithValue("@events", (long)file.Events);
                cmd.Parameters.AddWithValue("@min", file.MinTicks);
                cmd.Parameters.AddWithValue("@max", file.MaxTicks);
                cmd.Parameters.AddWithValue("@bytes", file.Bytes);
                cmd.Parameters.AddWithValue("@matches", file.Matches);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return new LogDeletion(id, at, user, filter, fromTicks, toTicks, allStored, events, files.Count, 0, 0, LogDeletionState.Running, null);
        }
    }

    /// <summary>The file has been written again without the deletion's events, or is gone.</summary>
    public void FileDone(long id, SegmentKey file)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM log_deletion_files WHERE deletion_id = @id AND node = @node AND segment = @segment";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@node", (long)file.Node.Value);
            cmd.Parameters.AddWithValue("@segment", unchecked((long)file.Id.Value));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The file could not be written again: it stays held, and what the deletion hides of it stays hidden.</summary>
    public void FileLeft(long id, SegmentKey file)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "UPDATE log_deletion_files SET left_as_is = 1 WHERE deletion_id = @id AND node = @node AND segment = @segment";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@node", (long)file.Node.Value);
            cmd.Parameters.AddWithValue("@segment", unchecked((long)file.Id.Value));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Sets how the deletion stands; a state that is an end takes <paramref name="finishedAt"/> with it.</summary>
    public void SetState(long id, LogDeletionState state, DateTimeOffset? finishedAt)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var tx   = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE log_deletions SET state = @state, finished_ticks = COALESCE(@finished, finished_ticks) WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@state", (int)state);
                cmd.Parameters.AddWithValue("@finished", (object?)finishedAt?.UtcTicks ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            if (state is LogDeletionState.Done or LogDeletionState.Stopped)
            {
                // Nothing is held for it any more.
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM log_deletion_files WHERE deletion_id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>The deletions, newest first.</summary>
    public IReadOnlyList<LogDeletion> List(int limit = 100)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            if (!TablesExist(conn)) return [];
            return Read(conn, "ORDER BY d.id DESC LIMIT @limit", limit);
        }
    }

    /// <summary>
    /// Every deletion that hid events — running, done, or done but for the files it could not write
    /// again — oldest first: all but the stopped ones, whose filter nothing could read. For the
    /// events of a file that was not served while they ran: written again, it leaves out what they
    /// asked to remove.
    /// </summary>
    public IReadOnlyList<LogDeletion> NotStopped()
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            if (!TablesExist(conn)) return [];
            return Read(conn, "WHERE d.state <> 3 ORDER BY d.id", null);
        }
    }

    /// <summary>
    /// The deletions that still hold files: the ones running, and the ones that could not write
    /// some files again. Oldest first.
    /// </summary>
    public IReadOnlyList<UnfinishedDeletion> Unfinished()
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            if (!TablesExist(conn)) return [];

            var unfinished = new List<UnfinishedDeletion>();
            foreach (var deletion in Read(conn, "WHERE d.state IN (0, 2) ORDER BY d.id", null))
            {
                var pending = new List<HeldFile>();
                var left    = new List<HeldFile>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT node, segment, events, min_ticks, max_ticks, bytes, matches, left_as_is
                    FROM log_deletion_files WHERE deletion_id = @id ORDER BY min_ticks, node, segment
                    """;
                cmd.Parameters.AddWithValue("@id", deletion.Id);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var file = new HeldFile(
                        new SegmentKey(new NodeId(checked((uint)r.GetInt64(0))), new SegmentId(unchecked((ulong)r.GetInt64(1)))),
                        checked((uint)r.GetInt64(2)), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6));
                    (r.GetInt64(7) != 0 ? left : pending).Add(file);
                }
                unfinished.Add(new UnfinishedDeletion(deletion, pending, left));
            }
            return unfinished;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static List<LogDeletion> Read(SqliteConnection conn, string tail, int? limit)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT d.id, d.created_ticks, d.user, d.filter, d.from_ticks, d.to_ticks, d.all_stored, d.events, d.files_total,
                   d.state, d.finished_ticks,
                   (SELECT COUNT(*) FROM log_deletion_files f WHERE f.deletion_id = d.id AND f.left_as_is = 0),
                   (SELECT COUNT(*) FROM log_deletion_files f WHERE f.deletion_id = d.id AND f.left_as_is <> 0)
            FROM log_deletions d {tail}
            """;
        if (limit is int n) cmd.Parameters.AddWithValue("@limit", n);
        using var r = cmd.ExecuteReader();

        var list = new List<LogDeletion>();
        while (r.Read())
        {
            int total   = (int)r.GetInt64(8);
            int pending = (int)r.GetInt64(11);
            int left    = (int)r.GetInt64(12);
            list.Add(new LogDeletion(
                Id:         r.GetInt64(0),
                At:         new DateTimeOffset(r.GetInt64(1), TimeSpan.Zero),
                User:       r.GetString(2),
                Filter:     r.GetString(3),
                FromTicks:  r.GetInt64(4),
                ToTicks:    r.GetInt64(5),
                AllStored:  r.GetInt64(6) != 0,
                Events:     r.GetInt64(7),
                FilesTotal: total,
                FilesDone:  Math.Max(0, total - pending - left),
                FilesLeft:  left,
                State:      (LogDeletionState)(int)r.GetInt64(9),
                FinishedAt: r.IsDBNull(10) ? null : new DateTimeOffset(r.GetInt64(10), TimeSpan.Zero)));
        }
        return list;
    }

    private static bool TablesExist(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('log_deletions', 'log_deletion_files')";
        return (long)cmd.ExecuteScalar()! == 2;
    }

    private void EnsureTables(SqliteConnection conn)
    {
        if (_tablesMade) return;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS log_deletions (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                created_ticks  INTEGER NOT NULL,
                user           TEXT    NOT NULL,
                filter         TEXT    NOT NULL,
                from_ticks     INTEGER NOT NULL,
                to_ticks       INTEGER NOT NULL,
                all_stored     INTEGER NOT NULL,
                events         INTEGER NOT NULL,
                files_total    INTEGER NOT NULL,
                state          INTEGER NOT NULL,
                finished_ticks INTEGER
            );
            CREATE TABLE IF NOT EXISTS log_deletion_files (
                deletion_id INTEGER NOT NULL,
                node        INTEGER NOT NULL,
                segment     INTEGER NOT NULL,
                events      INTEGER NOT NULL,
                min_ticks   INTEGER NOT NULL,
                max_ticks   INTEGER NOT NULL,
                bytes       INTEGER NOT NULL,
                matches     INTEGER NOT NULL,
                left_as_is  INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (deletion_id, node, segment)
            );
            """;
        cmd.ExecuteNonQuery();
        _tablesMade = true;
    }

    private SqliteConnection OpenConn()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        return conn;
    }
}
