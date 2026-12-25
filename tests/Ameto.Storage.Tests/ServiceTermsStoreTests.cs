using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// The retention terms of services an administrator set are kept in the database across restarts;
/// a table no terms can be is refused whole, with the cell named; and what the database holds
/// wrong never shortens a term: a wrong cell is the longest term, a table that cannot be read
/// removes nothing for a term until it is saved again.
/// </summary>
public sealed class ServiceTermsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-svcterms-" + Guid.NewGuid().ToString("N"));
    private readonly Entries _log = new();

    public ServiceTermsStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private ServiceTermsStore Open() => new(new ServerOptions { DataDirectory = _dir }, _log);

    private static readonly ServiceTermsRow Payments = new("payments-api", DebugDays: 1, InformationDays: 365, ErrorDays: 730);
    private static readonly ServiceTermsRow Gateway  = new("gateway", VerboseDays: 1, WarningDays: 30, FatalDays: 36_500);

    // ── What is saved ────────────────────────────────────────────────────────

    [Fact]
    public void With_nothing_saved_no_service_has_a_term_of_its_own()
    {
        var terms = Open().Get();

        Assert.Empty(terms.Rows);
        Assert.False(terms.HasOwnTerms);
        Assert.False(terms.IsUnreadable);
        Assert.Null(terms.OwnDays("payments-api", LogLevel.Error));
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public void A_saved_table_is_read_back_by_the_next_start_in_its_order()
    {
        Open().Set([Payments, Gateway]);

        var terms = Open().Get();

        Assert.Equal([Payments, Gateway], terms.Rows);
        Assert.True(terms.HasOwnTerms);
        Assert.Equal(730, terms.OwnDays("payments-api", LogLevel.Error));
        Assert.Null(terms.OwnDays("payments-api", LogLevel.Warning));   // an empty cell: the level's own term
        Assert.Equal(1, terms.OwnDays("gateway", LogLevel.Verbose));
        Assert.Equal(36_500, terms.OwnDays("gateway", LogLevel.Fatal));
        Assert.Null(terms.OwnDays("Gateway", LogLevel.Fatal));          // a service's name is its bytes
        Assert.Null(terms.OwnDays(null, LogLevel.Fatal));
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public void A_save_replaces_the_whole_table()
    {
        var store = Open();
        store.Set([Payments, Gateway]);

        store.Set([Gateway with { WarningDays = null }]);

        Assert.Equal([Gateway with { WarningDays = null }], store.Get().Rows);
        Assert.Equal([Gateway with { WarningDays = null }], Open().Get().Rows);
        Assert.Null(Open().Get().OwnDays("payments-api", LogLevel.Error));

        store.Set([]);
        Assert.Empty(Open().Get().Rows);
        Assert.False(Open().Get().HasOwnTerms);
    }

    [Fact]
    public void A_service_listed_with_every_cell_empty_is_kept_and_has_no_term_of_its_own()
    {
        Open().Set([new ServiceTermsRow("billing")]);

        var terms = Open().Get();

        Assert.Equal([new ServiceTermsRow("billing")], terms.Rows);
        Assert.False(terms.HasOwnTerms);
    }

    [Fact]
    public void The_term_of_an_event_is_its_services_own_or_else_its_levels()
    {
        var terms  = new ServiceTerms([Payments]);
        var policy = RetentionPolicy.Default;

        Assert.Equal(TimeSpan.FromDays(730), terms.TermOf("payments-api", LogLevel.Error, policy));
        Assert.Equal(policy.GetTtl(LogLevel.Warning), terms.TermOf("payments-api", LogLevel.Warning, policy));
        Assert.Equal(policy.GetTtl(LogLevel.Error), terms.TermOf("gateway", LogLevel.Error, policy));
        Assert.Equal(policy.GetTtl(LogLevel.Error), terms.TermOf(null, LogLevel.Error, policy));
    }

    // ── What is refused ──────────────────────────────────────────────────────

    public static TheoryData<ServiceTermsRow[], string, string> Refused => new()
    {
        { [new("a", DebugDays: 0)], "services[0].debugDays", "debugDays of 'a' must be between 1 and 36500 days, or empty" },
        { [new("a"), new("b", FatalDays: 36_501)], "services[1].fatalDays", "fatalDays of 'b' must be between 1 and 36500 days, or empty" },
        { [new("a", VerboseDays: -1)], "services[0].verboseDays", "between 1 and 36500" },
        { [new("a", InformationDays: int.MaxValue)], "services[0].informationDays", "between 1 and 36500" },
        { [new("a", WarningDays: 0)], "services[0].warningDays", "between 1 and 36500" },
        { [new("a", ErrorDays: 0)], "services[0].errorDays", "between 1 and 36500" },
        { [new("")], "services[0].service", "a name of 1 to 1024 bytes" },
        { [new(" a")], "services[0].service", "a name of 1 to 1024 bytes" },
        { [new("a ")], "services[0].service", "a name of 1 to 1024 bytes" },
        { [new("a\nb")], "services[0].service", "no control character" },
        { [new(new string('x', 1025))], "services[0].service", "a name of 1 to 1024 bytes" },
        { [new(new string('я', 513))], "services[0].service", "a name of 1 to 1024 bytes" },   // 1026 bytes in 513 letters
        { [new("a"), new("b"), new("a")], "services[2].service", "service 'a' is listed twice" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_table_no_terms_can_be_is_refused_whole_and_the_cell_named(ServiceTermsRow[] rows, string field, string says)
    {
        var store = Open();
        store.Set([Payments]);

        var refused = Assert.Throws<ArgumentException>(() => store.Set(rows));

        Assert.Equal(field, refused.ParamName);
        Assert.Contains(says, refused.Message);
        Assert.Equal([Payments], store.Get().Rows);
        Assert.Equal([Payments], Open().Get().Rows);
    }

    [Fact]
    public void The_bounds_themselves_are_accepted()
    {
        ServiceTermsRow[] rows =
        [
            new(new string('x', 1024), VerboseDays: 1, FatalDays: 36_500),
            new(new string('я', 512)),
            new("a b"),
        ];

        Open().Set(rows);

        Assert.Equal(rows, Open().Get().Rows);
    }

    [Fact]
    public void A_table_of_more_services_than_it_may_list_is_refused()
    {
        var rows = Enumerable.Range(0, ServiceTerms.MaxServices + 1).Select(i => new ServiceTermsRow("svc-" + i)).ToArray();

        var refused = Assert.Throws<ArgumentException>(() => Open().Set(rows));
        Assert.Equal("services", refused.ParamName);
        Assert.Contains("at most 1000 services", refused.Message);

        Open().Set(rows[..ServiceTerms.MaxServices]);
        Assert.Equal(ServiceTerms.MaxServices, Open().Get().Rows.Count);
    }

    // ── What the database holds wrong ────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(36_501)]
    [InlineData(long.MaxValue)]
    public void A_cell_no_term_can_be_is_read_as_the_longest_term_and_said(long days)
    {
        Open().Set([Payments]);
        Sql($"UPDATE service_terms SET error = {days} WHERE service = 'payments-api'");

        var terms = Open().Get();

        // What it was meant to be is not known: a term read as shorter would remove events for good.
        Assert.Equal(RetentionMath.MaxDays, terms.OwnDays("payments-api", LogLevel.Error));
        Assert.Equal(365, terms.OwnDays("payments-api", LogLevel.Information));
        Assert.False(terms.IsUnreadable);
        var said = Assert.Single(_log.Warnings);
        Assert.Contains("payments-api", said);
        Assert.Contains("Error", said);
        Assert.Contains("the longest term", said);
    }

    [Fact]
    public void A_row_that_names_no_service_is_left_out_and_said()
    {
        Open().Set([Payments, Gateway]);
        Sql("UPDATE service_terms SET service = ' padded' WHERE service = 'gateway'");

        var terms = Open().Get();

        Assert.Equal([Payments], terms.Rows);
        Assert.Contains("1 row(s)", Assert.Single(_log.Warnings));
    }

    [Fact]
    public void A_table_that_cannot_be_read_removes_nothing_for_a_term_until_it_is_saved_again()
    {
        Open().Set([Payments]);
        // A table of this name that is not the terms': reading it fails.
        Sql("DROP TABLE service_terms; CREATE TABLE service_terms (service TEXT PRIMARY KEY); INSERT INTO service_terms VALUES ('payments-api');");

        var store = Open();

        Assert.True(store.Get().IsUnreadable);
        Assert.Empty(store.Get().Rows);
        Assert.Contains("could not be read", Assert.Single(_log.Warnings));

        // Saved again, it is written anew whatever was there.
        store.Set([Gateway]);
        Assert.False(store.Get().IsUnreadable);
        Assert.Equal([Gateway], Open().Get().Rows);
        Assert.False(Open().Get().IsUnreadable);
    }

    // A table of the terms' name that is not theirs, with the real one kept beside it; and the real one put back.
    private const string Broken   = "ALTER TABLE service_terms RENAME TO kept; CREATE TABLE service_terms (service TEXT PRIMARY KEY);";
    private const string Repaired = "DROP TABLE service_terms; ALTER TABLE kept RENAME TO service_terms;";

    [Fact]
    public void A_table_that_could_not_be_read_is_read_again_and_taken_once_it_reads()
    {
        Open().Set([Payments]);
        Sql(Broken);
        var store = Open();
        Assert.True(store.Get().IsUnreadable);

        Sql(Repaired);
        // Not at every ask: a read that failed is made again at most once in a while.
        Assert.True(store.Get().IsUnreadable);

        store.RereadEvery = TimeSpan.Zero;
        Assert.Equal([Payments], store.Get().Rows);
        Assert.False(store.Get().IsUnreadable);
        Assert.Single(_log.Warnings);   // the read at the start; nothing since
    }

    [Fact]
    public void A_read_made_again_that_fails_again_is_not_said_again()
    {
        Open().Set([Payments]);
        Sql(Broken);
        var store = Open();
        store.RereadEvery = TimeSpan.Zero;

        for (int i = 0; i < 3; i++) Assert.True(store.Get().IsUnreadable);

        Assert.Single(_log.Warnings);
    }

    [Fact]
    public void A_save_over_a_table_that_reads_again_is_refused_and_that_table_is_in_force()
    {
        Open().Set([Payments]);
        Sql(Broken);
        var store = Open();
        Assert.True(store.Get().IsUnreadable);
        Sql(Repaired);

        // Whoever saves was shown an empty table: their save would wipe the terms that are there.
        Assert.Throws<ServiceTermsReadAgainException>(() => store.Set([Gateway]));

        Assert.Equal([Payments], store.Get().Rows);
        Assert.False(store.Get().IsUnreadable);
        Assert.Equal([Payments], Open().Get().Rows);

        // Shown the table as it is, they save over it as ever.
        store.Set([Payments, Gateway]);
        Assert.Equal([Payments, Gateway], Open().Get().Rows);
    }

    [Theory]
    [InlineData("'30d'")]
    [InlineData("2.9")]
    [InlineData("x'1e'")]
    public void A_cell_that_is_not_a_whole_number_is_read_as_the_longest_term_and_said(string cell)
    {
        Open().Set([Payments]);
        Sql($"UPDATE service_terms SET error = {cell} WHERE service = 'payments-api'");

        var terms = Open().Get();

        // Asked for as a number it would read as 30, as 2: a term nobody saved, and a short one.
        Assert.Equal(RetentionMath.MaxDays, terms.OwnDays("payments-api", LogLevel.Error));
        Assert.Equal(365, terms.OwnDays("payments-api", LogLevel.Information));
        Assert.False(terms.IsUnreadable);
        Assert.Contains("not a whole number of days", Assert.Single(_log.Warnings));
    }

    [Fact]
    public void A_table_that_could_not_be_written_leaves_the_terms_in_force_as_they_were()
    {
        var store = Open();
        store.Set([Payments]);
        // Something of this name that is no table: the save's first statement is refused.
        Sql("ALTER TABLE service_terms RENAME TO kept; CREATE VIEW service_terms AS SELECT 1 AS service;");

        Assert.Throws<SqliteException>(() => store.Set([Gateway]));

        Assert.Equal([Payments], store.Get().Rows);
        Assert.False(store.Get().IsUnreadable);

        // And once the database takes a save, the table is the one saved.
        Sql("DROP VIEW service_terms;");
        store.Set([Gateway]);
        Assert.Equal([Gateway], Open().Get().Rows);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string ConnStr => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "Ameto.db"), Pooling = false }.ToString();

    private void Sql(string sql)
    {
        using var conn = new SqliteConnection(ConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private sealed class Entries : ILogger<ServiceTermsStore>
    {
        private readonly List<string> _warnings = new();
        public IReadOnlyList<string> Warnings { get { lock (_warnings) return _warnings.ToArray(); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (logLevel < Microsoft.Extensions.Logging.LogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, exception));
        }
    }
}
