using Ameto.Query.Filtering;
using Microsoft.Data.Sqlite;

namespace Ameto.Mcp;

/// <summary>A query an AI profile saved for people.</summary>
/// <param name="ProfileName">The profile's name when it was saved; its own may have changed since, and the profile may be gone.</param>
/// <param name="Query">Its text as people run it: a token in it was replaced by the value it stood for.</param>
/// <param name="Asked">The same with the tokens it was asked with, and not their values: what the AI is shown of it.</param>
/// <param name="Reads">What it reads, its subqueries too: who may not see that is not shown the query.</param>
public sealed record AiQuery(
    string Id, string ProfileId, string ProfileName, string Name, string Query, string Asked, QuerySource Reads, DateTimeOffset SavedAt);

/// <summary>
/// The queries the AI saves for people (<c>queries_save</c>), in the shared <c>Ameto.db</c>: one list for everybody, apart from
/// the queries each user keeps for themselves. Like <see cref="McpStore"/> it has its own connection string to that file and its
/// own table. A query outlives its profile: people may be using it, and an admin removes what nobody needs.
/// </summary>
public sealed class AiQueryStore
{
    /// <summary>The most queries one profile keeps.</summary>
    public const int MaxPerProfile = 50;

    public const int MaxNameLength = 120;

    public enum Outcome { Saved, Replaced, TooMany }

    private const string Columns = "id, profile_id, profile_name, name, query, asked, reads, saved_at";

    private readonly string _connStr;

    public AiQueryStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _connStr = $"Data Source={Path.Combine(dataDirectory, "Ameto.db")}";
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS mcp_queries (
                id           TEXT    PRIMARY KEY,
                profile_id   TEXT    NOT NULL,
                profile_name TEXT    NOT NULL,
                name         TEXT    NOT NULL,
                name_key     TEXT    NOT NULL,
                query        TEXT    NOT NULL,
                asked        TEXT    NOT NULL,
                reads        INTEGER NOT NULL,
                saved_at     INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_mcp_queries_name ON mcp_queries(profile_id, name_key);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>All of them, the last saved first.</summary>
    public List<AiQuery> List() => Read($"SELECT {Columns} FROM mcp_queries ORDER BY saved_at DESC, name_key");

    /// <summary>Those of one profile, the last saved first.</summary>
    public List<AiQuery> Of(string profileId) =>
        Read($"SELECT {Columns} FROM mcp_queries WHERE profile_id = @p ORDER BY saved_at DESC, name_key", ("@p", profileId));

    /// <summary>Saves a query under a name, in the place of the one the profile has under it.</summary>
    public Outcome Save(McpProfile profile, string name, string query, string asked, QuerySource reads, DateTimeOffset now)
    {
        using var conn = Open();
        using var transaction = conn.BeginTransaction();
        int Run(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id",  Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("@p",   profile.Id);
            cmd.Parameters.AddWithValue("@pn",  profile.Name);
            cmd.Parameters.AddWithValue("@n",   name);
            cmd.Parameters.AddWithValue("@k",   name.ToUpperInvariant());
            cmd.Parameters.AddWithValue("@q",   query);
            cmd.Parameters.AddWithValue("@a",   asked);
            cmd.Parameters.AddWithValue("@r",   (int)reads);
            cmd.Parameters.AddWithValue("@t",   now.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@max", MaxPerProfile);
            return cmd.ExecuteNonQuery();
        }

        var outcome =
            Run("UPDATE mcp_queries SET profile_name = @pn, name = @n, query = @q, asked = @a, reads = @r, saved_at = @t WHERE profile_id = @p AND name_key = @k") > 0 ? Outcome.Replaced
            // The count is asked by the statement that inserts, so two calls at once cannot both be the last.
            : Run("""
                INSERT INTO mcp_queries (id, profile_id, profile_name, name, name_key, query, asked, reads, saved_at)
                SELECT @id, @p, @pn, @n, @k, @q, @a, @r, @t
                WHERE (SELECT COUNT(*) FROM mcp_queries WHERE profile_id = @p) < @max
                """) > 0 ? Outcome.Saved
            : Outcome.TooMany;
        transaction.Commit();
        return outcome;
    }

    public AiQuery? Find(string id) => Read($"SELECT {Columns} FROM mcp_queries WHERE id = @id", ("@id", id)).FirstOrDefault();

    public bool Delete(string id)
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM mcp_queries WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    private List<AiQuery> Read(string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        var list = new List<AiQuery>();
        while (r.Read())
            list.Add(new AiQuery(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), (QuerySource)r.GetInt32(6),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7))));
        return list;
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // The file is shared with the auth, alert and profile stores: wait out a writer of theirs rather than fail on it.
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return conn;
    }
}
