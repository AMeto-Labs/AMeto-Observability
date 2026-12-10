using System.Globalization;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Testing;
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

    private void Execute(string sql, params (string Name, object Value)[] parameters) => McpEarlierBuild.Execute(_dir, sql, parameters);

    private static string Now => McpEarlierBuild.Now;

    /// <summary>The tables of 42f09136, word for word, and rows as its store wrote them (<see cref="McpEarlierBuild.Write"/>).</summary>
    private void WriteAsTheEarlierBuild() => McpEarlierBuild.Write(_dir);

    /// <summary>The rules as the earlier build's own query reads them: it knows one table, and every row of it is a rule for logs.</summary>
    private List<(string Id, string Field, MaskAction Action)> RulesAsTheEarlierBuildReadsThem() => McpEarlierBuild.Rules(_dir);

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
        var name   = store.UpsertRule(null, " @NAME ", null, MaskAction.Hash, McpSignals.Logs);   // on the span's name as on any field: as given
        Assert.Equal(McpSignals.Logs, name.Signals);

        var reopened = Open().Current.Rules.ToDictionary(static r => r.Id);
        Assert.Equal(McpSignals.Traces,                     reopened[traces.Id].Signals);
        Assert.Equal(McpSignals.Logs | McpSignals.Traces,   reopened[both.Id].Signals);
        Assert.Equal(["payments"],                          reopened[both.Id].Services);
        Assert.Equal(McpSignals.Logs,                       reopened[name.Id].Signals);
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

        // Given another action that hides, it gets the signals of its kind, all three: it still
        // hides the property.
        Assert.Equal(McpSignals.All, store.UpsertRule("r-name", "@name", ["payments"], MaskAction.Remove).Signals);
        Assert.Contains(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name" && r.Action == MaskAction.Remove);
        Assert.True(store.Current.Policy(McpMaskingMode.Standard, McpSignals.Logs).HidesField("@name", ["payments"]));

        // Turned into a keep, it is a keep made here on @name: one for the span's name.
        Assert.Equal(McpSignals.Traces, store.UpsertRule("r-name", "@name", ["payments"], MaskAction.Keep).Signals);
        Assert.DoesNotContain(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name");

        // The keep for the log property, saved again, stays one: it does not become a keep that
        // shows the span's name in Strict mode, nor stop keeping the property.
        Assert.Equal(McpSignals.Logs, store.UpsertRule("r-name-keep", "@name", ["kiosk"], MaskAction.Keep).Signals);
        Assert.True(store.Current.Policy(McpMaskingMode.Strict, McpSignals.Logs).KeepsEverywhere("@name", ["kiosk"]));
        Assert.False(store.Current.Policy(McpMaskingMode.Strict, McpSignals.Traces).KeepsEverywhere(McpMaskRule.SpanName, ["kiosk"]));
        Assert.Contains(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name-keep" && r.Action == MaskAction.Keep);

        // Signals named are taken as named, on @name as on any field.
        Assert.Equal(McpSignals.Traces, store.UpsertRule("r-name-keep", "@name", ["kiosk"], MaskAction.Keep, McpSignals.Traces).Signals);
        Assert.DoesNotContain(RulesAsTheEarlierBuildReadsThem(), static r => r.Id == "r-name-keep");

        var reopened = Open().Current.Rules.ToDictionary(static r => r.Id);
        Assert.Equal(McpSignals.Traces, reopened["r-name"].Signals);
        Assert.Equal(McpSignals.Traces, reopened["r-name-keep"].Signals);
    }

    [Fact]
    public void ARuleThatHides_KeepsItsSignalsOnAndOffName_AndAKeepMovedAcrossItTakesThoseOfAKeepOnItsNewField()
    {
        var store = Open();

        // A rule that hides keeps its own signals while its action stays, wherever it moves — onto
        // @name and off it as anywhere — and gets all three with another action that hides.
        var hidden = store.UpsertRule(null, "span.secret", null, MaskAction.Hash, McpSignals.Traces);
        Assert.Equal(McpSignals.Traces, store.UpsertRule(hidden.Id, "@name", null, MaskAction.Hash).Signals);
        Assert.Equal(McpSignals.Traces, store.UpsertRule(hidden.Id, "span.secret", null, MaskAction.Hash).Signals);
        var property = store.UpsertRule(null, "@name", null, MaskAction.Remove, McpSignals.Logs);
        Assert.Equal(McpSignals.Logs, store.UpsertRule(property.Id, "@name", ["kiosk"], MaskAction.Remove).Signals);
        Assert.Equal(McpSignals.Logs, store.UpsertRule(property.Id, "Customer.Name", null, MaskAction.Remove).Signals);
        Assert.Equal(McpSignals.All,  store.UpsertRule(property.Id, "@name", null, MaskAction.Hash).Signals);

        // A keep on @name that names none is one for the span's name; saved again there, it keeps
        // its own signals, as given or not.
        var name = store.UpsertRule(null, "@name", null, MaskAction.Keep);
        Assert.Equal(McpSignals.Traces, name.Signals);
        Assert.Equal(McpSignals.Logs | McpSignals.Traces, store.UpsertRule(name.Id, "@name", null, MaskAction.Keep, McpSignals.Logs | McpSignals.Traces).Signals);
        Assert.Equal(McpSignals.Logs | McpSignals.Traces, store.UpsertRule(name.Id, "@name", ["kiosk"], MaskAction.Keep).Signals);

        // A keep that moves onto @name or off it takes those of a keep on its new field — traces on
        // @name, logs anywhere else — whatever it had where it was: they may be only what a keep
        // was given there, and a keep for logs moved onto @name would show the log property whole
        // in Strict mode, which nothing says it was written for.
        Assert.Equal(McpSignals.Logs,   store.UpsertRule(name.Id, "http.route", null, MaskAction.Keep).Signals);
        Assert.Equal(McpSignals.Traces, store.UpsertRule(name.Id, "@name", null, MaskAction.Keep).Signals);
        var kept = store.UpsertRule(null, "OrderId", null, MaskAction.Keep);
        Assert.Equal(McpSignals.Logs,   kept.Signals);
        Assert.Equal(McpSignals.Traces, store.UpsertRule(kept.Id, "@name", null, MaskAction.Keep).Signals);
        Assert.Equal(McpSignals.Logs,   store.UpsertRule(kept.Id, "OrderId", null, MaskAction.Keep).Signals);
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
