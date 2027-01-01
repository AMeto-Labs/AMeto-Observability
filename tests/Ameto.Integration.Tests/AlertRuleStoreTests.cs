using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// Alert rules now live in Ameto.db (one row per rule) instead of a single
/// alerts.json. These cover the migration off the legacy file, the row-level
/// isolation that a JSON array never had, and the channel-type case-insensitivity
/// that was silently breaking rule loading on real deployments.
/// </summary>
public sealed class AlertRuleStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-alerts-" + Guid.NewGuid().ToString("N"));

    public AlertRuleStoreTests() => Directory.CreateDirectory(_dir);
    // The store pools its connections to Ameto.db, and so do the ones these facts open to look
    // behind it; the helper clears the pool.
    public void Dispose() => TestDataDirectory.Delete(_dir);

    /// <summary>Identity protector — keeps the test independent of the AES key file.</summary>
    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }

    private AlertRuleStore NewStore() =>
        new(_dir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);

    private static long RuleRowCount(string dir)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(dir, "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM alert_rules";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // ── A TraceQL filter saved before its strings had escapes (#214) ──────────

    [Fact]
    public void ATraceFilterSavedBeforeStringsHadEscapes_AsksTheSame_AndItsRowIsLeftAloneUntilTheRuleIsSaved()
    {
        Sql("CREATE TABLE alert_rules (id TEXT PRIMARY KEY, data TEXT NOT NULL, updated_at TEXT NOT NULL)");
        SaveAsBefore("digits", @"{ name =~ ""/\d+"" }");
        SaveAsBefore("plain",  @"{ name = ""GET /"" }");
        SaveAsBefore("broken", @"{ name = ""\d }");
        SaveAsBefore("logs",   @"@mt like '\d""\d""'", source: "Log");
        SaveAsBefore("old",    @"{ .a = ""\d"" }", measure: false);
        var rows = Data();

        for (int start = 0; start < 2; start++)
        {
            var store = NewStore();
            Assert.Equal((@"{ name =~ `/\d+` }", @"{ name =~ ""/\d+"" }"), Filters(store, "digits"));
            Assert.Equal((@"{ name = ""GET /"" }", null),       Filters(store, "plain"));
            Assert.Equal((@"{ name = ""\d }", null),            Filters(store, "broken"));   // it did not parse, and does not
            Assert.Equal((@"@mt like '\d""\d""'", null),        Filters(store, "logs"));     // not TraceQL
            Assert.Equal((@"{ .a = ""\d"" }", null),            Filters(store, "old"));      // a rule whose filter nothing reads
            Assert.Equal(rows, Data());
        }

        // Saved, the row has the text that is read, and that text is not read as the one before, which is
        // kept beside it: a page opened before sends it yet. A new rule has none.
        var saved = NewStore();
        saved.Upsert(saved.GetById("digits")!);
        saved.Upsert(TraceRule("tab", @"{ .a = ""x\ty"" }"));
        for (int start = 0; start < 2; start++)
        {
            saved = NewStore();
            Assert.Equal((@"{ name =~ `/\d+` }", @"{ name =~ ""/\d+"" }"), Filters(saved, "digits"));
            Assert.Equal((@"{ .a = ""x\ty"" }", null),    Filters(saved, "tab"));
        }

        // Once the rule has another filter it is kept still, and a save that gives it none drops it.
        saved.Upsert(TraceRule("digits", "{ status = error }", before: @"{ name =~ ""/\d+"" }"));
        Assert.Equal(("{ status = error }", @"{ name =~ ""/\d+"" }"), Filters(NewStore(), "digits"));
        saved.Upsert(TraceRule("digits", "{ status = error }"));
        Assert.Equal(("{ status = error }", null), Filters(NewStore(), "digits"));
    }

    [Fact]
    public void ATraceFilterTheReleaseBeforeSavedAfterARollback_IsReadAsItWroteIt_UnlessItKeptOurs()
    {
        var store = NewStore();
        store.Upsert(TraceRule("kept",   @"{ .a = ""x\ty"" }"));
        store.Upsert(TraceRule("edited", @"{ .a = ""x\ty"" }", before: @"{ .z = ""\z"" }"));
        store.Upsert(TraceRule("turned", @"{ .a = ""x\ty"" }"));
        store.Upsert(TraceRule("plain",  @"{ .a = ""x\ty"" }", before: @"{ .z = ""\z"" }"));

        // The release before writes a rule's data and its time, and names no other column.
        SaveAsBefore("kept",   @"{ .a = ""x\ty"" }");
        SaveAsBefore("edited", @"{ .b = ""x\ty"" }");
        SaveAsBefore("new",    @"{ .c = ""x\ty"" }");
        SaveAsBefore("plain",  @"{ .d = ""x"" }");

        store = NewStore();
        Assert.Equal((@"{ .a = ""x\ty"" }", null),                  Filters(store, "kept"));
        Assert.Equal((@"{ .b = `x\ty` }", @"{ .b = ""x\ty"" }"),   Filters(store, "edited"));
        Assert.Equal((@"{ .c = `x\ty` }", @"{ .c = ""x\ty"" }"),   Filters(store, "new"));
        Assert.Equal((@"{ .d = ""x"" }", null),                     Filters(store, "plain"));   // what it had before ours is not what this one had

        // A rule made another kind of rule keeps no mark of the filter it had.
        store.Upsert(new AlertRule { Id = "turned", Name = "turned", Source = AlertSource.Log, Filter = "@l = 'Error'" });
        SaveAsBefore("turned", @"{ .a = ""x\ty"" }");
        Assert.Equal((@"{ .a = `x\ty` }", @"{ .a = ""x\ty"" }"), Filters(NewStore(), "turned"));
    }

    /// <summary>
    /// A rule that counts traces is kept whole, and its row has what a release without such rules reads: a filter and a count.
    /// Turned off by that release, which writes what it knows, it is the rule that release had, and no search is made up for
    /// it.
    /// </summary>
    [Fact]
    public void ARuleThatCountsTraces_IsKeptWithItsSearch_AndWithWhatAnEarlierReleaseReads()
    {
        var search = new AlertTraceSearch { Service = "checkout", Name = @"/pay\d", Status = "Error", MinDurationMs = 0.1, MaxDurationMs = 1e6, HttpStatus = "5xx" };
        var near   = search.NearQuery();
        foreach (var (id, of) in new[] { ("fields", search), ("all", new AlertTraceSearch()) })
            NewStore().Upsert(new AlertRule
            {
                Id = id, Name = id, Source = AlertSource.Trace, TraceSearch = of, Filter = of.NearQuery(), Measure = new AlertMeasure(),
            });

        var store = NewStore();
        Assert.Equal((search, true, false), (store.GetById("fields")!.TraceSearch, store.GetById("fields")!.IsTraceCount, store.GetById("fields")!.IsTraceQuery));
        Assert.Equal((new AlertTraceSearch(), true), (store.GetById("all")!.TraceSearch, store.GetById("all")!.IsTraceCount));
        Assert.Equal((near, null), Filters(store, "fields"));
        using (var row = System.Text.Json.JsonDocument.Parse(Data().Single(r => r.StartsWith("fields ", StringComparison.Ordinal)).Split(' ', 3)[2]))
        {
            Assert.Equal((near, "Count"), (row.RootElement.GetProperty("Filter").GetString(), row.RootElement.GetProperty("Measure").GetProperty("Kind").GetString()));
            Assert.Equal(["Service", "Name", "Status", "MinDurationMs", "MaxDurationMs", "HttpStatus"],
                row.RootElement.GetProperty("TraceSearch").EnumerateObject().Select(p => p.Name));
        }

        SaveAsBefore("fields", near);
        store = NewStore();
        Assert.Equal((null, false, true), (store.GetById("fields")!.TraceSearch, store.GetById("fields")!.IsTraceCount, store.GetById("fields")!.IsTraceQuery));
        Assert.Equal((near, null), Filters(store, "fields"));
    }

    private static (string?, string?) Filters(AlertRuleStore store, string id) =>
        (store.GetById(id)!.Filter, store.GetById(id)!.FilterBeforeEscapes);

    private static AlertRule TraceRule(string id, string filter, string? before = null) => new()
    {
        Id = id, Name = id, Source = AlertSource.Trace, Filter = filter, FilterBeforeEscapes = before, Measure = new AlertMeasure { Kind = AlertMeasureKind.Count },
    };

    /// <summary>A rule's row as the release before writes it.</summary>
    private void SaveAsBefore(string id, string filter, string source = "Trace", bool measure = true) => Sql(
        """
        INSERT INTO alert_rules (id, data, updated_at) VALUES (@id, @data, '2026-12-01')
        ON CONFLICT(id) DO UPDATE SET data = @data, updated_at = '2026-12-02'
        """,
        ("@id", id),
        ("@data", System.Text.Json.JsonSerializer.Serialize(new
        {
            Id = id, Name = id, Enabled = true, Source = source, Filter = filter, Threshold = 1, WindowSeconds = 300,
            Measure = measure ? new { Kind = "Count" } : null, Channels = Array.Empty<object>(),
        })));

    private void Sql(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private List<string> Data()
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id || ' ' || updated_at || ' ' || data FROM alert_rules ORDER BY id";
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(r.GetString(0));
        return rows;
    }

    // ── Migration ─────────────────────────────────────────────────────────────

    [Fact]
    public void MigratesLegacyJson_WithPascalCaseTelegramChannel()
    {
        // The exact shape observed on the VPS: PascalCase field names, a telegram
        // channel (no Url) — which the old case-sensitive converter mis-routed to
        // WebhookChannel and threw "missing required property Url", taking the whole
        // file down.
        var json = """
        [
          {
            "Id": "f1b3bf89",
            "Name": "ProfileCreated",
            "Enabled": true,
            "Severity": "Info",
            "Source": "Log",
            "Comparator": "GreaterOrEqual",
            "Threshold": 1,
            "WindowSeconds": 600,
            "Filter": "@m like 'Profile created%'",
            "Channels": [
              { "BotToken": "secret-token", "ChatId": "8081209694", "Type": "telegram" }
            ],
            "Template": "new profile"
          }
        ]
        """;
        File.WriteAllText(Path.Combine(_dir, "alerts.json"), json);

        var store = NewStore();

        // Rule loaded, telegram channel intact.
        var rules = store.GetAll();
        Assert.Single(rules);
        var rule = rules[0];
        Assert.Equal("ProfileCreated", rule.Name);
        var ch = Assert.IsType<TelegramChannel>(Assert.Single(rule.Channels));
        Assert.Equal("8081209694", ch.ChatId);
        Assert.Equal("secret-token", ch.BotToken);

        // Persisted into the DB and the legacy file archived away.
        Assert.Equal(1, RuleRowCount(_dir));
        Assert.False(File.Exists(Path.Combine(_dir, "alerts.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "alerts.json.migrated")));

        // A second store reads from the DB (no re-import) and sees the same rule.
        var store2 = NewStore();
        Assert.Single(store2.GetAll());
    }

    // ── CRUD round-trip ───────────────────────────────────────────────────────

    [Fact]
    public void Upsert_Delete_RoundtripThroughDb()
    {
        var store = NewStore();
        var rule = new AlertRule
        {
            Id = "r1", Name = "High errors", Enabled = true,
            Source = AlertSource.Log, Comparator = AlertComparator.GreaterOrEqual, Threshold = 5,
            Filter = "@l = 'Error'",
            Channels = new List<AlertChannel> { new TelegramChannel { ChatId = "123", BotToken = "tok" } },
        };
        store.Upsert(rule);

        // Visible to a fresh store (persisted), secret survives the round-trip.
        var reloaded = NewStore().GetById("r1");
        Assert.NotNull(reloaded);
        Assert.Equal("High errors", reloaded!.Name);
        Assert.Equal("tok", ((TelegramChannel)reloaded.Channels[0]).BotToken);

        Assert.True(store.Delete("r1"));
        Assert.Empty(NewStore().GetAll());
        Assert.Equal(0, RuleRowCount(_dir));
    }

    // ── Row-level isolation ───────────────────────────────────────────────────

    [Fact]
    public void CorruptRow_IsSkipped_OthersStillLoad()
    {
        var store = NewStore();
        store.Upsert(new AlertRule { Id = "good", Name = "OK", Source = AlertSource.Log });

        // Inject a garbage row directly — the single-file JSON store would have
        // thrown for the whole set; the DB store must skip just this one.
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO alert_rules (id, data, updated_at) VALUES ('bad', '{ not json', @ts)";
            cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var loaded = NewStore().GetAll();
        Assert.Single(loaded);
        Assert.Equal("good", loaded[0].Id);
    }

    // ── Rules saved before measures and groups ────────────────────────────────

    /// <summary>
    /// A row exactly as the store wrote it before measures and groups existed reads as the rule it
    /// was: a count of the filter's events, no groups, one incident — read by the road every log rule
    /// took then (<see cref="AlertRule.IsPlainLogCount"/>).
    /// </summary>
    [Fact]
    public void A_row_written_before_measures_and_groups_reads_as_the_rule_it_was()
    {
        NewStore();   // creates the table
        const string row = """
            {"Id":"old1","Name":"Errors","Enabled":true,"Severity":"Critical","Source":"Log","Comparator":"GreaterOrEqual",
             "Threshold":5,"WindowSeconds":600,"ForSeconds":60,"CooldownSeconds":900,"RepeatSeconds":0,"EscalateSeconds":0,
             "Filter":"@l = 'Error'","NoData":false,"TraceMetric":"ErrorRatePct","Channels":[]}
            """;
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO alert_rules (id, data, updated_at) VALUES ('old1', @data, @ts)";
            cmd.Parameters.AddWithValue("@data", row);
            cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var rule = Assert.Single(NewStore().GetAll());
        Assert.Null(rule.Measure);
        Assert.Null(rule.GroupBy);
        Assert.False(rule.PerGroup);
        Assert.Equal(AlertRule.DefaultMaxGroups, rule.MaxGroups);
        Assert.True(rule.IsPlainLogCount);
        Assert.False(rule.IsPerGroup);
        Assert.Equal((AlertComparator.GreaterOrEqual, 5d), (rule.EffectiveComparator, rule.EffectiveThreshold));
    }

    /// <summary>
    /// Trace and metric rows as the build before trace measures (42f09136) wrote them — copied from
    /// a database that build wrote through its own API — read as the rules they were: a trace rule
    /// of a service and a statistic, not a TraceQL one; a metric rule's aggregation, quantile,
    /// label filter and keys as saved, an aggregation the engine reads as <c>last</c> included.
    /// </summary>
    [Fact]
    public void Trace_and_metric_rows_written_before_trace_measures_read_as_the_rules_they_were()
    {
        NewStore();   // creates the table
        string[] rows =
        [
            """{"Id":"275b8b4e","Name":"legacy count, no service","Enabled":true,"Severity":"Warning","Source":"Trace","Comparator":"GreaterOrEqual","Threshold":41,"WindowSeconds":1800,"ForSeconds":0,"CooldownSeconds":60,"RepeatSeconds":0,"EscalateSeconds":0,"NoData":false,"PerGroup":false,"MaxGroups":20,"TraceMetric":"SpanCount","Channels":[]}""",
            """{"Id":"f00af6ab","Name":"legacy avg checkout","Enabled":true,"Severity":"Warning","Source":"Trace","Comparator":"GreaterOrEqual","Threshold":50,"WindowSeconds":1800,"ForSeconds":0,"CooldownSeconds":60,"RepeatSeconds":0,"EscalateSeconds":0,"NoData":false,"PerGroup":false,"MaxGroups":20,"Service":"checkout","TraceMetric":"AvgDurationMs","Channels":[]}""",
            """{"Id":"b3cc818e","Name":"metric worst route, prod","Enabled":true,"Severity":"Warning","Source":"Metric","Comparator":"GreaterOrEqual","Threshold":50,"WindowSeconds":1800,"ForSeconds":0,"CooldownSeconds":60,"RepeatSeconds":0,"EscalateSeconds":0,"NoData":false,"PerGroup":false,"MaxGroups":20,"Metric":"http_latency","Aggregation":"max","GroupBy":["route"],"Labels":{"env":"prod"},"TraceMetric":"ErrorRatePct","Channels":[]}""",
            """{"Id":"ad26f7e8","Name":"metric quantile","Enabled":true,"Severity":"Warning","Source":"Metric","Comparator":"GreaterOrEqual","Threshold":50,"WindowSeconds":1800,"ForSeconds":0,"CooldownSeconds":60,"RepeatSeconds":0,"EscalateSeconds":0,"NoData":false,"PerGroup":false,"MaxGroups":20,"Metric":"http_latency","Aggregation":"quantile","Quantile":0.95,"TraceMetric":"ErrorRatePct","Channels":[]}""",
            """{"Id":"ad7b165a","Name":"metric odd aggregation","Enabled":true,"Severity":"Warning","Source":"Metric","Comparator":"GreaterOrEqual","Threshold":50,"WindowSeconds":1800,"ForSeconds":0,"CooldownSeconds":60,"RepeatSeconds":0,"EscalateSeconds":0,"NoData":false,"PerGroup":false,"MaxGroups":20,"Metric":"http_latency","Aggregation":"median","TraceMetric":"ErrorRatePct","Channels":[]}""",
        ];
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}"))
        {
            conn.Open();
            foreach (var row in rows)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO alert_rules (id, data, updated_at) VALUES (@id, @data, @ts)";
                cmd.Parameters.AddWithValue("@id", System.Text.Json.JsonDocument.Parse(row).RootElement.GetProperty("Id").GetString());
                cmd.Parameters.AddWithValue("@data", row);
                cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
                cmd.ExecuteNonQuery();
            }
        }

        var rules = NewStore().GetAll().ToDictionary(r => r.Id);
        Assert.Equal(5, rules.Count);

        var all = rules["275b8b4e"];
        Assert.Equal((AlertSource.Trace, (string?)null, TraceMetricKind.SpanCount), (all.Source, all.Service, all.TraceMetric));
        var avg = rules["f00af6ab"];
        Assert.Equal(("checkout", TraceMetricKind.AvgDurationMs), (avg.Service, avg.TraceMetric));
        foreach (var t in new[] { all, avg })
        {
            Assert.Null(t.Measure);
            Assert.Null(t.Filter);
            Assert.False(t.IsTraceQuery);
            Assert.False(t.IsPerGroup);
            Assert.False(t.ReadsGroups);
        }

        var worst = rules["b3cc818e"];
        Assert.Equal(("http_latency", "max"), (worst.Metric, worst.Aggregation));
        Assert.Equal(new[] { "route" }, worst.GroupBy);
        Assert.Equal(new Dictionary<string, string> { ["env"] = "prod" }, worst.Labels);
        Assert.Equal(("quantile", 0.95), (rules["ad26f7e8"].Aggregation, rules["ad26f7e8"].Quantile));
        Assert.Equal("median", rules["ad7b165a"].Aggregation);
        foreach (var m in new[] { worst, rules["ad26f7e8"], rules["ad7b165a"] })
        {
            Assert.Null(m.Measure);
            Assert.False(m.PerGroup);
            Assert.False(m.IsPerGroup);
        }
    }

    /// <summary>
    /// Every property of a rule survives the store — written, then read by a fresh store. The rule
    /// is mapped onto a DTO and back field by field, so a property added to one side and not the
    /// other would be lost silently; this asks every public property, not a list of them.
    /// </summary>
    [Fact]
    public void Every_rule_property_survives_the_store()
    {
        var rule = new AlertRule
        {
            Id = "all", Name = "Everything", Enabled = false, Severity = AlertSeverity.Critical, Source = AlertSource.Log,
            Comparator = AlertComparator.LessThan, Threshold = 7.5, Window = TimeSpan.FromMinutes(7), For = TimeSpan.FromMinutes(2),
            Cooldown = TimeSpan.FromMinutes(3), RepeatInterval = TimeSpan.FromMinutes(4), EscalateAfter = TimeSpan.FromMinutes(5),
            Filter = "@l = 'Error'", NoData = true,
            Measure = new AlertMeasure { Kind = AlertMeasureKind.CountOf, Property = "Elapsed" },
            PerGroup = true, MaxGroups = 42,
            Metric = "m", Aggregation = "max", Quantile = 0.9, GroupBy = ["@service", "RequestPath"],
            Labels = new Dictionary<string, string> { ["k"] = "v" }, Service = "svc", TraceMetric = TraceMetricKind.P99Ms,
            Channels =
            [
                new TelegramChannel { ChatId = "1", BotToken = "t" },
                new WebhookChannel  { Url = "https://hooks.invalid/x", Headers = new() { ["Authorization"] = "Bearer h" } },
            ],
            Template = "{{name}}",
        };
        NewStore().Upsert(rule);
        var back = NewStore().GetById("all")!;

        foreach (var p in typeof(AlertRule).GetProperties())
        {
            if (!p.CanWrite) continue;   // the derived ones: computed from the rest
            Assert.True(
                System.Text.Json.JsonSerializer.Serialize(p.GetValue(rule)) == System.Text.Json.JsonSerializer.Serialize(p.GetValue(back)),
                $"{p.Name} did not survive the store");
        }

        // The loop above writes a channel as the base type its list declares — its kind and no more.
        // Each channel as what it is: the chat, the token, the URL and the header, in their places.
        static string[] Channels(AlertRule r) => r.Channels.Select(c => System.Text.Json.JsonSerializer.Serialize(c, c.GetType())).ToArray();
        Assert.Equal(Channels(rule), Channels(back));
        Assert.Contains("Bearer h", Channels(back)[1]);
    }
}
