using System.Globalization;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// The AI section's store across builds: a database an earlier build wrote (the schema and rows of
/// 42f09136, before rules had signals) read by this one, a restart, and the way back — what the
/// earlier build reads of a database this one has written, and what this one makes of an edit
/// the earlier build made.
/// </summary>
public sealed class McpSignalStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-mcp-signals-" + Guid.NewGuid().ToString("N"));

    public McpSignalStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }

    private McpStore Open() => new(_dir, new NoopProtector(), NullLogger<McpStore>.Instance);

    private SqliteConnection Connect()
    {
        var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}");
        conn.Open();
        return conn;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = Connect();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static string Now => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The tables of 42f09136, word for word, and rows as its store wrote them.</summary>
    private void WriteAsTheEarlierBuild()
    {
        Execute("""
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
        Execute("""
            INSERT INTO mcp_profiles (id, name, key_hash, tools, services, masking_mode, created_at)
            VALUES ('old-profile', 'old', 'old-key-hash',
                    '["logs_overview","logs_search","logs_aggregate","logs_context","logs_fields"]', '["payments"]', 1, @at)
            """, ("@at", Now));

        foreach (var (id, field, action) in (ReadOnlySpan<(string, string, MaskAction)>)
                 [("r-hash", "CardNumber", MaskAction.Hash), ("r-remove", "*Password*", MaskAction.Remove),
                  ("r-last4", "Iban", MaskAction.KeepLast4), ("r-keep", "Pan", MaskAction.Keep), ("r-name", "@name", MaskAction.Hash)])
            Execute("INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES (@id, @field, '[]', @action, @at)",
                    ("@id", id), ("@field", field), ("@action", (int)action), ("@at", Now));

        // The marker of an installation the earlier build set up, and a setting of its own.
        foreach (var (key, value) in (ReadOnlySpan<(string, string)>)
                 [("rules_seeded", "1"), ("disabled_tools", "[\"logs_context\"]"),
                  ("token_secret", Convert.ToBase64String(new byte[32])), ("token_secret_created_at", "2026-11-01T00:00:00.0000000+00:00")])
            Execute("INSERT INTO mcp_settings (key, value) VALUES (@k, @v)", ("@k", key), ("@v", value));
    }

    /// <summary>The rules as the earlier build's own query reads them: it knows one table, and every row of it is a rule for logs.</summary>
    private List<(string Id, string Field, MaskAction Action)> RulesAsTheEarlierBuildReadsThem()
    {
        using var conn = Connect();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, field, services, action FROM mcp_mask_rules ORDER BY created_at, field";
        using var r = cmd.ExecuteReader();
        var rules = new List<(string, string, MaskAction)>();
        while (r.Read()) rules.Add((r.GetString(0), r.GetString(1), (MaskAction)r.GetInt32(3)));
        return rules;
    }

    [Fact]
    public void ADatabaseOfTheEarlierBuild_IsReadWithTheSignalsOfEachRulesKind_AndNothingAdded()
    {
        WriteAsTheEarlierBuild();
        var store = Open();
        var snapshot = store.Current;

        // The profile is offered what it was: the five log tools, and no trace tool on its own.
        var profile = Assert.Single(snapshot.Profiles);
        Assert.Equal(["payments"], profile.Services);
        Assert.Equal(McpMaskingMode.Strict, profile.MaskingMode);
        Assert.Equal(
            ["logs_aggregate", "logs_fields", "logs_overview", "logs_search"],   // logs_context is switched off in the settings
            McpToolHost.Offered(profile, snapshot, McpSignals.Logs | McpSignals.Traces).Select(static t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["logs_context"], snapshot.Settings.DisabledTools);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T00:00:00Z", CultureInfo.InvariantCulture), store.SecretCreatedAt);

        // A rule that hides applies to every signal; a keep to logs alone. By its action, not its
        // field: the rule on @name was one for logs too.
        var rules = snapshot.Rules.ToDictionary(static r => r.Id);
        Assert.Equal(5, rules.Count);   // an upgrade adds no rule: the pack is a new installation's
        Assert.Equal(McpSignals.All,    rules["r-hash"].Signals);
        Assert.Equal(McpSignals.All,    rules["r-remove"].Signals);
        Assert.Equal(McpSignals.All,    rules["r-last4"].Signals);
        Assert.Equal(McpSignals.Logs,   rules["r-keep"].Signals);
        Assert.Equal(McpSignals.All,    rules["r-name"].Signals);

        // So a keep written for a log property opens nothing of a span: Strict hides the attribute.
        Assert.True(snapshot.Policy(McpMaskingMode.Strict, McpSignals.Traces).HidesField("Pan", []));
        Assert.False(snapshot.Policy(McpMaskingMode.Strict, McpSignals.Logs).HidesField("Pan", []));

        // And the rule on @name still hides the log property stored under that name, as it did
        // there — CLEF takes such a key as a property — and in a span, the span's name.
        Assert.True(snapshot.Policy(McpMaskingMode.Standard, McpSignals.Logs).HidesField("@name", []));
        Assert.True(snapshot.Policy(McpMaskingMode.Standard, McpSignals.Traces).HidesField(McpMaskRule.SpanName, []));
    }

    [Fact]
    public void ANewInstallation_StartsWithThePersonalDataPack_Once()
    {
        var store = Open();
        int seeded = store.Current.Rules.Count;
        Assert.All(McpRulePacks.PersonalDataPack.Fields,
                   f => Assert.True(McpRulePacks.Holds(store.Current.Rules, McpRulePacks.PersonalDataPack, f), f));

        // Deleted by an admin, a seeded rule stays deleted: the seeding is a marker's, not an empty table's.
        var first = store.Current.Rules[0];
        Assert.True(store.DeleteRule(first.Id));
        var reopened = Open();
        Assert.Equal(seeded - 1, reopened.Current.Rules.Count);
        Assert.DoesNotContain(reopened.Current.Rules, r => r.Id == first.Id);
    }

    [Fact]
    public void TheSignalsOfARule_OutliveARestart()
    {
        WriteAsTheEarlierBuild();
        var store = Open();
        var traces = store.UpsertRule(null, "span.secret", null, MaskAction.Hash, McpSignals.Traces);
        var both   = store.UpsertRule(null, "both.kept", ["payments"], MaskAction.Keep, McpSignals.Logs | McpSignals.Traces);
        var name   = store.UpsertRule(null, " @NAME ", null, MaskAction.Hash, McpSignals.Logs);   // a span's name is for traces, whatever it is given
        Assert.Equal(McpSignals.Traces, name.Signals);

        var reopened = Open().Current.Rules.ToDictionary(static r => r.Id);
        Assert.Equal(McpSignals.Traces,                     reopened[traces.Id].Signals);
        Assert.Equal(McpSignals.Logs | McpSignals.Traces,   reopened[both.Id].Signals);
        Assert.Equal(["payments"],                          reopened[both.Id].Services);
        Assert.Equal(McpSignals.Traces,                     reopened[name.Id].Signals);
        Assert.Equal(McpSignals.Logs,                       reopened["r-keep"].Signals);
    }

    [Fact]
    public void ARuleOnNameTheEarlierBuildWrote_SavedAgainHere_GoesOnDoingWhatItDidInLogs()
    {
        WriteAsTheEarlierBuild();
        // And a keep on @name, which that build read as a keep for the log property of that name.
        Execute("INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES ('r-name-keep', '@name', '[\"kiosk\"]', @action, @at)",
                ("@action", (int)MaskAction.Keep), ("@at", Now));
        var store = Open();
        Assert.Equal(McpSignals.Logs, store.Current.Rules.Single(static r => r.Id == "r-name-keep").Signals);

        // Saved again naming no signals — a service added, the action kept — the rule that hid the
        // log property goes on hiding it, here and back on the earlier build, which reads one
        // table; and it hides the span's name as before.
        Assert.Equal(McpSignals.All, store.UpsertRule("r-name", "@name", ["payments"], MaskAction.Hash).Signals);
        Assert.Contains(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name" && r.Field == "@name" && r.Action == MaskAction.Hash);
        Assert.True(store.Current.Policy(McpMaskingMode.Standard, McpSignals.Logs).HidesField("@name", ["payments"]));
        Assert.True(store.Current.Policy(McpMaskingMode.Standard, McpSignals.Traces).HidesField(McpMaskRule.SpanName, ["payments"]));

        // Given another action that hides, it still hides the property.
        Assert.Equal(McpSignals.Traces | McpSignals.Logs, store.UpsertRule("r-name", "@name", ["payments"], MaskAction.Remove).Signals);
        Assert.Contains(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name" && r.Action == MaskAction.Remove);
        Assert.True(store.Current.Policy(McpMaskingMode.Standard, McpSignals.Logs).HidesField("@name", ["payments"]));

        // Turned into a keep, it is a keep made here on @name: one for the span's name.
        Assert.Equal(McpSignals.Traces, store.UpsertRule("r-name", "@name", ["payments"], MaskAction.Keep).Signals);

        // The keep for the log property, saved again, stays one: it does not become a keep that
        // shows the span's name in Strict mode, nor stop keeping the property.
        Assert.Equal(McpSignals.Logs, store.UpsertRule("r-name-keep", "@name", ["kiosk"], MaskAction.Keep).Signals);
        Assert.True(store.Current.Policy(McpMaskingMode.Strict, McpSignals.Logs).KeepsEverywhere("@name", ["kiosk"]));
        Assert.False(store.Current.Policy(McpMaskingMode.Strict, McpSignals.Traces).KeepsEverywhere(McpMaskRule.SpanName, ["kiosk"]));

        // Signals named are those of a rule made here; and a rule moved onto @name from another
        // field takes nothing of what it did there.
        Assert.Equal(McpSignals.Traces, store.UpsertRule("r-name-keep", "@name", ["kiosk"], MaskAction.Keep, McpSignals.Logs).Signals);
        Assert.Equal(McpSignals.Traces, store.UpsertRule("r-hash", "@name", null, MaskAction.Hash).Signals);
        Assert.DoesNotContain(RulesAsTheEarlierBuildReadsThem(), static r => r.Id is "r-name-keep" or "r-hash");

        var reopened = Open().Current.Rules.ToDictionary(static r => r.Id);
        Assert.Equal(McpSignals.Traces, reopened["r-name"].Signals);
        Assert.Equal(McpSignals.Traces, reopened["r-name-keep"].Signals);
    }

    [Fact]
    public void BackOnTheEarlierBuild_ARuleForTracesAloneIsNotRead_AndItsEditsNeverWidenAKeep()
    {
        WriteAsTheEarlierBuild();
        var store  = Open();
        var traces = store.UpsertRule(null, "span.secret", null, MaskAction.Keep, McpSignals.Traces);
        var both   = store.UpsertRule(null, "both.kept", null, MaskAction.Keep, McpSignals.Logs | McpSignals.Traces);
        var hidden = store.UpsertRule(null, "span.hidden", null, MaskAction.Hash, McpSignals.Traces | McpSignals.Metrics);

        // The earlier build reads one table: a rule that does not apply to logs is not in it, so
        // after a rollback a keep written for traces alone does not start to apply to logs.
        var seen = RulesAsTheEarlierBuildReadsThem();
        Assert.DoesNotContain(seen, r => r.Id == traces.Id);
        Assert.DoesNotContain(seen, r => r.Id == hidden.Id);
        Assert.Contains(seen, r => r.Id == both.Id && r.Field == "both.kept" && r.Action == MaskAction.Keep);

        // The earlier build edits a row with the statement it has, which knows no signals: the
        // field of a keep for logs and traces changes. Its signals were set for another field, so
        // this build reads the row as a rule that names none — a keep for logs alone.
        Execute("""
            INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES (@id, @field, '[]', @action, @at)
            ON CONFLICT(id) DO UPDATE SET field = excluded.field, services = excluded.services, action = excluded.action
            """, ("@id", both.Id), ("@field", "other.kept"), ("@action", (int)MaskAction.Keep), ("@at", Now));
        // And a rule it adds names none either.
        Execute("INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES ('r-new', 'new.kept', '[]', @action, @at)",
                ("@action", (int)MaskAction.Keep), ("@at", Now));

        var after = Open().Current.Rules.ToDictionary(static r => r.Id);
        Assert.Equal("other.kept", after[both.Id].Field);
        Assert.Equal(McpSignals.Logs, after[both.Id].Signals);
        Assert.Equal(McpSignals.Logs, after["r-new"].Signals);
        Assert.Equal(McpSignals.Traces, after[traces.Id].Signals);
        Assert.Equal(McpSignals.Traces | McpSignals.Metrics, after[hidden.Id].Signals);

        // An edit that leaves the row as it was leaves its signals as they were.
        var untouched = Open();
        untouched.UpsertRule(both.Id, "other.kept", null, MaskAction.Keep, McpSignals.Logs | McpSignals.Traces);
        Execute("UPDATE mcp_mask_rules SET field = field WHERE id = @id", ("@id", both.Id));
        Assert.Equal(McpSignals.Logs | McpSignals.Traces, Open().Current.Rules.Single(r => r.Id == both.Id).Signals);
    }
}
