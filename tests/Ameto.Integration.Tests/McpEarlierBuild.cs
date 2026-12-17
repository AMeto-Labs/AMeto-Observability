using System.Globalization;
using Ameto.Mcp;
using Microsoft.Data.Sqlite;

namespace Ameto.Integration.Tests;

/// <summary>
/// The AI section's database as the build before signals (42f09136) wrote it: its tables, word for
/// word, and rows as its store wrote them — and the rules as that build's own query reads them
/// back. For a store opened on it (<see cref="McpSignalStoreTests"/>) and for a host started on it.
/// </summary>
internal static class McpEarlierBuild
{
    public static string Database(string dir) => Path.Combine(dir, "Ameto.db");

    public static string Now => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    public static void Execute(string dir, string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = new SqliteConnection($"Data Source={Database(dir)}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The tables of 42f09136; a profile made without a list of tools; five rules — a hash, a remove,
    /// a keepLast4, a keep, and a hash on <c>@name</c> (<c>r-name</c>), all for every service; the
    /// marker of an installation that build set up, and settings of its own.
    /// </summary>
    public static void Write(string dir)
    {
        Execute(dir, """
            CREATE TABLE IF NOT EXISTS mcp_profiles (
                id                 TEXT    PRIMARY KEY,
                name               TEXT    NOT NULL,
                description        TEXT    NOT NULL DEFAULT '',
                key_hash           TEXT    NOT NULL,
                tools_mode         INTEGER NOT NULL DEFAULT 0,
                tools              TEXT    NOT NULL DEFAULT '[]',
                services           TEXT    NOT NULL DEFAULT '[]',
                masking_mode       INTEGER NOT NULL DEFAULT 0,
                free_filters       INTEGER NOT NULL DEFAULT 1,
                max_events         INTEGER NOT NULL DEFAULT 200,
                max_window_minutes INTEGER NOT NULL DEFAULT 1440,
                calls_per_minute   INTEGER NOT NULL DEFAULT 30,
                created_by         TEXT    NOT NULL DEFAULT '',
                created_at         TEXT    NOT NULL,
                last_call_ms       INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_mcp_profiles_key ON mcp_profiles(key_hash);

            CREATE TABLE IF NOT EXISTS mcp_mask_rules (
                id         TEXT    PRIMARY KEY,
                field      TEXT    NOT NULL,
                services   TEXT    NOT NULL DEFAULT '[]',
                action     INTEGER NOT NULL DEFAULT 0,
                created_at TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mcp_tools (
                id         TEXT    PRIMARY KEY,
                name       TEXT    NOT NULL,
                published  INTEGER NOT NULL DEFAULT 0,
                payload    TEXT    NOT NULL,
                created_by TEXT    NOT NULL DEFAULT '',
                created_at TEXT    NOT NULL,
                updated_at TEXT    NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_mcp_tools_name ON mcp_tools(name);

            CREATE TABLE IF NOT EXISTS mcp_settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """);

        // A profile made without a list of tools: that build gave it every built-in tool it had.
        Execute(dir, """
            INSERT INTO mcp_profiles (id, name, key_hash, tools, services, masking_mode, created_at)
            VALUES ('old-profile', 'old', 'old-key-hash',
                    '["logs_overview","logs_search","logs_aggregate","logs_context","logs_fields"]', '["payments"]', 1, @at)
            """, ("@at", Now));

        foreach (var (id, field, action) in (ReadOnlySpan<(string, string, MaskAction)>)
                 [("r-hash", "CardNumber", MaskAction.Hash), ("r-remove", "*Password*", MaskAction.Remove),
                  ("r-last4", "Iban", MaskAction.KeepLast4), ("r-keep", "Pan", MaskAction.Keep), ("r-name", "@name", MaskAction.Hash)])
            Execute(dir, "INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES (@id, @field, '[]', @action, @at)",
                    ("@id", id), ("@field", field), ("@action", (int)action), ("@at", Now));

        // The marker of an installation the earlier build set up, and a setting of its own.
        foreach (var (key, value) in (ReadOnlySpan<(string, string)>)
                 [("rules_seeded", "1"), ("disabled_tools", "[\"logs_context\"]"),
                  ("token_secret", Convert.ToBase64String(new byte[32])), ("token_secret_created_at", "2026-11-01T00:00:00.0000000+00:00")])
            Execute(dir, "INSERT INTO mcp_settings (key, value) VALUES (@k, @v)", ("@k", key), ("@v", value));
    }

    /// <summary>The rules as the earlier build's own query reads them: it knows one table, and every row of it is a rule for logs.</summary>
    public static List<(string Id, string Field, MaskAction Action)> Rules(string dir)
    {
        using var conn = new SqliteConnection($"Data Source={Database(dir)}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, field, services, action FROM mcp_mask_rules ORDER BY created_at, field";
        using var r = cmd.ExecuteReader();
        var rules = new List<(string, string, MaskAction)>();
        while (r.Read()) rules.Add((r.GetString(0), r.GetString(1), (MaskAction)r.GetInt32(3)));
        return rules;
    }
}
