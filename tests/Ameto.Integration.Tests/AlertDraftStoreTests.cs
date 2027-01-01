using Ameto.Alerts;
using Ameto.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>The rules AI assistants propose, as the server keeps them until an admin decides.</summary>
public sealed class AlertDraftStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-drafts-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private AlertDraftStore Open() => new(_dir, NullLogger<AlertDraftStore>.Instance);

    private static AlertRule Rule(string id, string filter = "@l = 'Error'") => new()
    {
        Id = id, Name = "Rule " + id, Source = AlertSource.Log, Filter = filter, Threshold = 2.5, Comparator = AlertComparator.LessThan,
        Window = TimeSpan.FromMinutes(7), For = TimeSpan.FromMinutes(2), Severity = AlertSeverity.Critical, GroupBy = ["Merchant"], PerGroup = true,
        Measure = new AlertMeasure { Kind = AlertMeasureKind.Avg, Property = "Elapsed" },
    };

    [Fact]
    public void ADraft_IsReadBackWhole_AfterARestart()
    {
        Assert.Equal(AlertDraftStore.Outcome.Saved, Open().Save("p1", "Team", Rule("a", "CardNumber = '4111111111111111'"), Rule("a", "CardNumber = 'h:0123456789ab'"), "why", false, Now));
        Assert.Equal(AlertDraftStore.Outcome.Saved, Open().Save("p2", "Other", Rule("b"), Rule("b"), "why", false, Now));

        var store = Open();
        Assert.Equal(["b", "a"], store.List().Select(static d => d.Id));
        var draft = Assert.Single(store.Of("p1"));
        Assert.Equal(("a", "p1", "Team", "why", Now), (draft.Id, draft.ProfileId, draft.ProfileName, draft.Why, draft.SavedAt));
        Assert.Equal(("CardNumber = '4111111111111111'", "CardNumber = 'h:0123456789ab'"), (draft.Rule.Filter, draft.Asked.Filter));
        var (rule, asked) = (draft.Rule, Rule("a"));
        Assert.Equal((asked.Name, asked.Threshold, asked.Comparator, asked.Window, asked.For, asked.Severity, asked.PerGroup, asked.Measure!.Kind, asked.Measure.Property),
                     (rule.Name, rule.Threshold, rule.Comparator, rule.Window, rule.For, rule.Severity, rule.PerGroup, rule.Measure!.Kind, rule.Measure.Property));
        Assert.Equal(asked.GroupBy, rule.GroupBy);
        Assert.Empty(rule.Channels);
    }

    [Fact]
    public void AProfileReplacesItsOwn_AndADraftIsTakenOnce()
    {
        var store = Open();
        store.Save("p1", "Team", Rule("a"), Rule("a"), "why", false, Now);
        Assert.Equal(AlertDraftStore.Outcome.Gone,     store.Save("p2", "Other", Rule("a"), Rule("a"), "theirs", true, Now));
        Assert.Equal(AlertDraftStore.Outcome.Gone,     store.Save("p1", "Team", Rule("z"), Rule("z"), "none", true, Now));
        Assert.Equal(AlertDraftStore.Outcome.Replaced, store.Save("p1", "Team", Rule("a", "x = 1"), Rule("a", "x = 1"), "better", true, Now));
        Assert.Equal(("better", "x = 1"), (store.Get("a")!.Why, store.Get("a")!.Rule.Filter));
        Assert.True(store.Delete("a"));
        Assert.False(store.Delete("a"));
        Assert.Null(store.Get("a"));
    }

    [Fact]
    public void TwoAtOnce_DoNotBothTakeTheLastPlace()
    {
        var store = Open();
        var outcomes = new AlertDraftStore.Outcome[AlertDraftStore.MaxPerProfile + 8];
        Parallel.For(0, outcomes.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => outcomes[i] = store.Save("p1", "Team", Rule("r" + i), Rule("r" + i), "why", false, Now));
        Assert.Equal(AlertDraftStore.MaxPerProfile, outcomes.Count(static o => o == AlertDraftStore.Outcome.Saved));
        Assert.Equal(AlertDraftStore.Outcome.Saved, store.Save("p2", "Other", Rule("other"), Rule("other"), "why", false, Now));
    }

    [Fact]
    public void ADraftThatCannotBeRead_DoesNotTakeTheOthersWithIt()
    {
        var store = Open();
        store.Save("p1", "Team", Rule("a"), Rule("a"), "why", false, Now);
        store.Save("p1", "Team", Rule("b"), Rule("b"), "why", false, Now);
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE alert_drafts SET rule = '{' WHERE id = 'a'";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        Assert.Equal(["b"], store.List().Select(static d => d.Id));
        Assert.True(store.Delete("a"));
    }
}
