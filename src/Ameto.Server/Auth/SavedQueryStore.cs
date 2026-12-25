using Microsoft.Data.Sqlite;

namespace Ameto.Server.Auth;

/// <summary>A query a user keeps under a name.</summary>
internal sealed record SavedQuery(string Id, string Name, string Query, DateTimeOffset UpdatedAt);

/// <summary>
/// The queries each user keeps by name for the Query page, in the shared auth db. A user has their own
/// and sees no other's: a query is passed on as a link that holds its text. Cold path, as
/// <see cref="SearchHistoryStore"/> beside it.
/// </summary>
internal sealed class SavedQueryStore(AuthDatabase db)
{
    /// <summary>More than anybody finds their way in, and a bound on what one account can store.</summary>
    public const int MaxPerUser = 200;

    public enum Outcome { Saved, NameTaken, TooMany, NotFound }

    public List<SavedQuery> List(string username)
    {
        using var conn = db.Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, query, updated_at FROM saved_queries WHERE username = @u ORDER BY name_key";
        cmd.Parameters.AddWithValue("@u", username);
        using var r = cmd.ExecuteReader();
        var list = new List<SavedQuery>();
        while (r.Read())
            list.Add(new SavedQuery(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
        return list;
    }

    public (Outcome Outcome, SavedQuery? Saved) Create(string username, string name, string query)
    {
        var saved = New(Guid.NewGuid().ToString("N"), name, query);
        using var conn = db.Open();
        using var cmd  = conn.CreateCommand();
        // The count is asked by the statement that inserts, so two requests at once cannot both be the last.
        cmd.CommandText = """
            INSERT INTO saved_queries (id, username, name, name_key, query, updated_at)
            SELECT @id, @u, @n, @k, @q, @t
            WHERE (SELECT COUNT(*) FROM saved_queries WHERE username = @u) < @max
            """;
        Bind(cmd, username, saved);
        cmd.Parameters.AddWithValue("@max", MaxPerUser);
        try { return cmd.ExecuteNonQuery() > 0 ? (Outcome.Saved, saved) : (Outcome.TooMany, null); }
        catch (SqliteException e) when (IsNameTaken(e)) { return (Outcome.NameTaken, null); }
    }

    public (Outcome Outcome, SavedQuery? Saved) Update(string username, string id, string name, string query)
    {
        var saved = New(id, name, query);
        using var conn = db.Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "UPDATE saved_queries SET name = @n, name_key = @k, query = @q, updated_at = @t WHERE id = @id AND username = @u";
        Bind(cmd, username, saved);
        try { return cmd.ExecuteNonQuery() > 0 ? (Outcome.Saved, saved) : (Outcome.NotFound, null); }
        catch (SqliteException e) when (IsNameTaken(e)) { return (Outcome.NameTaken, null); }
    }

    public bool Delete(string username, string id)
    {
        using var conn = db.Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM saved_queries WHERE id = @id AND username = @u";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@u",  username);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static SavedQuery New(string id, string name, string query) =>
        new(id, name, query, DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private static void Bind(SqliteCommand cmd, string username, SavedQuery saved)
    {
        cmd.Parameters.AddWithValue("@id", saved.Id);
        cmd.Parameters.AddWithValue("@u",  username);
        cmd.Parameters.AddWithValue("@n",  saved.Name);
        cmd.Parameters.AddWithValue("@k",  saved.Name.ToUpperInvariant());
        cmd.Parameters.AddWithValue("@q",  saved.Query);
        cmd.Parameters.AddWithValue("@t",  saved.UpdatedAt.ToUnixTimeMilliseconds());
    }

    /// <summary>SQLITE_CONSTRAINT_UNIQUE: the one unique index of the table is a user's names.</summary>
    private static bool IsNameTaken(SqliteException e) => e.SqliteExtendedErrorCode == 2067;
}
