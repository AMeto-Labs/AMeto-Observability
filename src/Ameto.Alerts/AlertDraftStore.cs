using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>A rule an AI assistant proposes, until an admin approves or rejects it.</summary>
/// <param name="Id">Of the draft, and of the rule it becomes.</param>
/// <param name="ProfileName">The AI profile's name when it wrote the draft; its own may have changed since, and the profile may be gone.</param>
/// <param name="Rule">The rule as it would work, with no channels: an admin picks those.</param>
/// <param name="Asked">The same with the masking tokens it was asked with, and not their values: what the AI is shown of it.</param>
/// <param name="Why">What the AI says the rule is for.</param>
public sealed record AlertDraft(
    string Id, string ProfileId, string ProfileName, AlertRule Rule, AlertRule Asked, string Why, DateTimeOffset SavedAt);

/// <summary>
/// The rules AI assistants propose (<c>alerts_create</c>), in the shared <c>Ameto.db</c> and in a table of their own: nothing
/// here is a rule, so nothing here is checked or sent, by this build or by one from before drafts. A draft outlives its
/// profile.
/// </summary>
public sealed class AlertDraftStore
{
    /// <summary>The most drafts of one profile that wait for an admin.</summary>
    public const int MaxPerProfile = 20;

    public enum Outcome
    {
        Saved,
        Replaced,
        /// <summary>The profile has as many drafts waiting as it may.</summary>
        TooMany,
        /// <summary>The draft to replace is not there, or is another profile's.</summary>
        Gone,
    }

    private const string Columns = "id, profile_id, profile_name, rule, asked, why, saved_at";

    private readonly string                   _connStr;
    private readonly ILogger<AlertDraftStore> _logger;

    public AlertDraftStore(string dataDirectory, ILogger<AlertDraftStore> logger)
    {
        _logger = logger;
        Directory.CreateDirectory(dataDirectory);
        _connStr = $"Data Source={Path.Combine(dataDirectory, "Ameto.db")}";
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS alert_drafts (
                id           TEXT    PRIMARY KEY,
                profile_id   TEXT    NOT NULL,
                profile_name TEXT    NOT NULL,
                rule         TEXT    NOT NULL,
                asked        TEXT    NOT NULL,
                why          TEXT    NOT NULL,
                saved_at     INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_alert_drafts_profile ON alert_drafts(profile_id);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Keeps a draft under the id of its rule: a new one, or — with <paramref name="replaces"/> — in the place of one of the
    /// profile's own that still waits.
    /// </summary>
    public Outcome Save(string profileId, string profileName, AlertRule rule, AlertRule asked, string why, bool replaces, DateTimeOffset now)
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.Parameters.AddWithValue("@id",  rule.Id);
        cmd.Parameters.AddWithValue("@p",   profileId);
        cmd.Parameters.AddWithValue("@pn",  profileName);
        cmd.Parameters.AddWithValue("@r",   AlertRuleStore.WriteDefinition(rule));
        cmd.Parameters.AddWithValue("@a",   AlertRuleStore.WriteDefinition(asked));
        cmd.Parameters.AddWithValue("@w",   why);
        cmd.Parameters.AddWithValue("@t",   now.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@max", MaxPerProfile);
        if (replaces)
        {
            cmd.CommandText = "UPDATE alert_drafts SET profile_name = @pn, rule = @r, asked = @a, why = @w, saved_at = @t WHERE id = @id AND profile_id = @p";
            return cmd.ExecuteNonQuery() > 0 ? Outcome.Replaced : Outcome.Gone;
        }
        // Counted in the statement that writes: two calls at once do not both find the last place free.
        cmd.CommandText = $"""
            INSERT INTO alert_drafts ({Columns})
            SELECT @id, @p, @pn, @r, @a, @w, @t
            WHERE (SELECT COUNT(*) FROM alert_drafts WHERE profile_id = @p) < @max
            """;
        return cmd.ExecuteNonQuery() > 0 ? Outcome.Saved : Outcome.TooMany;
    }

    /// <summary>Every draft, the last saved first.</summary>
    public List<AlertDraft> List() => Read("", null);

    /// <summary>The drafts of one profile, the last saved first.</summary>
    public List<AlertDraft> Of(string profileId) => Read("WHERE profile_id = @key", profileId);

    public AlertDraft? Get(string id) => Read("WHERE id = @key", id) is [var draft] ? draft : null;

    /// <summary>Takes a draft away, as it becomes a rule or is rejected. True for one caller alone.</summary>
    public bool Delete(string id)
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM alert_drafts WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    private List<AlertDraft> Read(string where, string? key)
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM alert_drafts {where} ORDER BY saved_at DESC, rowid DESC";
        if (key is not null) cmd.Parameters.AddWithValue("@key", key);
        var drafts = new List<AlertDraft>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string id = r.GetString(0);
            try
            {
                drafts.Add(new AlertDraft(
                    id, r.GetString(1), r.GetString(2), AlertRuleStore.ReadDefinition(r.GetString(3)), AlertRuleStore.ReadDefinition(r.GetString(4)),
                    r.GetString(5), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6))));
            }
            catch (System.Text.Json.JsonException e)
            {
                // Of a later build, or damaged: it does not take the others with it.
                _logger.LogError(e, "The alert draft {Id} could not be read and is not shown", id);
            }
        }
        return drafts;
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        using var pragma = conn.CreateCommand();
        // The file is shared with the other stores: wait out a writer of theirs rather than fail on it.
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }
}
