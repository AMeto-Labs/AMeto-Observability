using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// Persists <see cref="AlertRule"/> definitions to the shared <c>Ameto.db</c>
/// SQLite database (table <c>alert_rules</c>, one row per rule).
///
/// Row-level storage is deliberately robust: each rule is loaded independently,
/// so a single unparseable rule is skipped (and logged) instead of taking the
/// whole rule set down — the failure mode the old single-JSON-file store had.
/// Channel secrets stay encrypted at rest inside each row's payload. One that cannot be decrypted —
/// the server was started with another master key, or the value is damaged — stays so in the loaded
/// rule too, and saving the rule writes it back as it was: with the old key it is read again.
///
/// A one-time migration imports a legacy <c>alerts.json</c> on first start and
/// renames it aside.
/// </summary>
public sealed class AlertRuleStore : IDisposable
{
    private readonly string                    _connStr;
    private readonly string                    _legacyJsonPath;
    private readonly ISecretProtector          _protector;
    private readonly ILogger<AlertRuleStore>   _logger;
    private readonly object                    _lock = new();

    private volatile IReadOnlyList<AlertRule>  _rules = [];

    /// <summary>
    /// The ids of the rules whose rows the store could not read at its start — a rule a later build
    /// wrote, with a channel this build does not know, or a damaged row: not known to this run, and
    /// not deleted (<see cref="MayHoldUnread"/>). Replaced whole, under <see cref="_lock"/>.
    /// </summary>
    private volatile IReadOnlySet<string>      _unread = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>False when the read of the rules at the start failed before its end: a rule not known may be one it did not reach.</summary>
    private volatile bool                      _readWhole = true;

    // Fired whenever the rule list changes.
    public event Action? RulesChanged;

    /// <summary>When each rule was last saved.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _savedAt = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        Converters                  = { new AlertChannelConverter() },
    };

    public AlertRuleStore(string dataDirectory, ISecretProtector protector, ILogger<AlertRuleStore> logger)
    {
        _protector      = protector;
        _logger         = logger;
        _connStr        = $"Data Source={Path.Combine(dataDirectory, "Ameto.db")}";
        _legacyJsonPath = Path.Combine(dataDirectory, "alerts.json");

        Directory.CreateDirectory(dataDirectory);
        InitTable();
        MigrateLegacyJsonIfPresent();
        LoadFromDb();
    }

    public IReadOnlyList<AlertRule> GetAll() => _rules;

    public AlertRule? GetById(string id) =>
        _rules.FirstOrDefault(r => r.Id == id);

    /// <summary>
    /// When the rule was last saved, turned on or off included: what its history says of the time before may be of another
    /// condition. Null for a rule that is not here, and for one whose row does not say.
    /// </summary>
    public DateTimeOffset? SavedAt(string id) => _savedAt.TryGetValue(id, out var at) ? at : null;

    /// <summary>
    /// Whether a rule this store does not hold may be in its database all the same: its row did not
    /// parse at the start, or the read of the rules failed before it. Such a rule is not deleted, and
    /// what is kept of it — its state, its groups — is kept (#203).
    /// </summary>
    public bool MayHoldUnread(string id) => !_readWhole || _unread.Contains(id);

    /// <summary>Upserts a rule (its own row) and refreshes the in-memory list.</summary>
    public IReadOnlyList<AlertRule> Upsert(AlertRule rule)
    {
        lock (_lock)
        {
            WriteRow(rule);
            _savedAt[rule.Id] = DateTimeOffset.UtcNow;
            var list  = _rules.ToList();
            int index = list.FindIndex(r => r.Id == rule.Id);
            if (index >= 0) list[index] = rule;
            else            list.Add(rule);
            _rules = list.AsReadOnly();
        }
        RulesChanged?.Invoke();
        return _rules;
    }

    /// <summary>Removes a rule's row and refreshes the in-memory list.</summary>
    public bool Delete(string id)
    {
        bool removed;
        lock (_lock)
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM alert_rules WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            removed = cmd.ExecuteNonQuery() > 0;
            if (removed)
            {
                _rules = _rules.Where(r => r.Id != id).ToList().AsReadOnly();
                // A rule whose row the start could not read, deleted by its id: deleted now.
                if (_unread.Contains(id)) _unread = _unread.Where(u => u != id).ToHashSet(StringComparer.Ordinal);
            }
        }
        if (removed) RulesChanged?.Invoke();
        return removed;
    }

    // ── Persistence (SQLite) ──────────────────────────────────────────────────

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitTable()
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS alert_rules (
                id         TEXT PRIMARY KEY,
                data       TEXT NOT NULL,   -- serialized AlertRuleDto (channels + encrypted secrets)
                updated_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        // filter_go: the filter as this build last wrote it — a TraceQL one's strings have escapes (#214).
        // Null, or not the rule's filter: the filter was written before them, or by the release before after
        // a rollback, which names no such column and leaves it as it is (ReadFilterBeforeEscapes).
        // filter_before: the text it had before them (AlertRule.FilterBeforeEscapes), of a rule saved since.
        foreach (string column in (string[])["filter_go", "filter_before"])
        {
            cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM pragma_table_info('alert_rules') WHERE name = '{column}')";
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 0) continue;
            cmd.CommandText = $"ALTER TABLE alert_rules ADD COLUMN {column} TEXT NULL";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// A TraceQL filter saved before its strings had escapes, in words that ask the same now — in memory:
    /// the row keeps its text until the rule is saved, so until then a rollback finds it as it was. One
    /// with a string that is not closed is left as it is, and the rule says why it is not checked. Of a filter
    /// this build wrote, only the text it had before is taken, from the column a save keeps it in.
    /// </summary>
    private void ReadFilterBeforeEscapes(string id, AlertRuleDto dto, string? writtenNow, string? before)
    {
        if (dto.Filter == writtenNow) { dto.FilterBeforeEscapes = before; return; }
        if (dto.Filter is not { } saved) return;
        if (dto.Measure is null || ParseEnum(dto.Source, AlertSource.Log) != AlertSource.Trace) return;   // AlertRule.IsTraceQuery
        string now = TraceQLString.FromBeforeEscapes(saved);
        if (now == saved) return;
        dto.Filter = now;
        dto.FilterBeforeEscapes = saved;
        _logger.LogInformation(
            "Alert rule {Id}: its TraceQL filter was saved when a backslash in quotes stood for itself; it is read as {Filter}, saved as {Saved}",
            id, now, saved);
    }

    private void LoadFromDb()
    {
        var rules  = new List<AlertRule>();
        var unread = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT id, data, filter_go, filter_before, updated_at FROM alert_rules";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id  = r.GetString(0);
                var raw = r.GetString(1);
                try
                {
                    // Row-level isolation: a single corrupt rule is skipped, not fatal.
                    var dto = JsonSerializer.Deserialize<AlertRuleDto>(raw, _jsonOpts);
                    if (dto is null) { unread.Add(id); continue; }
                    ReadFilterBeforeEscapes(id, dto, r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));
                    rules.Add(FromDto(dto));
                    if (DateTimeOffset.TryParse(r.GetString(4), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out var savedAt))
                        _savedAt[rules[^1].Id] = savedAt;
                }
                catch (Exception ex)
                {
                    unread.Add(id);
                    _logger.LogError(ex, "Skipping unparseable alert rule {Id}", id);
                }
            }
        }
        catch (Exception ex)
        {
            _readWhole = false;
            _logger.LogError(ex, "Failed to load alert rules from the database");
        }
        _unread = unread;
        _rules  = rules.AsReadOnly();
        _logger.LogInformation("Loaded {Count} alert rule(s) from the database", _rules.Count);
        WarnOfUnreadableSecrets();
    }

    /// <summary>Says once, at the start, which rules have a channel that gets nothing for a secret that cannot be read.</summary>
    private void WarnOfUnreadableSecrets()
    {
        const int Named = 10;
        var names = _rules.Where(static r => r.Channels.Any(static c => c.FindUnreadableSecrets().Count > 0))
                          .Select(static r => r.Name).ToList();
        if (names.Count == 0) return;
        _logger.LogWarning(
            "{Count} alert rule(s) have a channel whose secret cannot be read: it was encrypted with another master key, or it is damaged. "
          + "Nothing is sent to such a channel until the server is started with the old key, or the secret is entered again in the rule: {Rules}",
            names.Count, string.Join(", ", names.Take(Named)) + (names.Count > Named ? $" and {names.Count - Named} more" : ""));
    }

    private void WriteRow(AlertRule rule)
    {
        try
        {
            var json = JsonSerializer.Serialize(ToDto(rule), _jsonOpts);
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_rules (id, data, updated_at, filter_go, filter_before) VALUES (@id, @data, @ts, @go, @before)
                ON CONFLICT(id) DO UPDATE SET data = @data, updated_at = @ts, filter_go = @go, filter_before = @before
                """;
            cmd.Parameters.AddWithValue("@id",   rule.Id);
            cmd.Parameters.AddWithValue("@data", json);
            cmd.Parameters.AddWithValue("@ts",   DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@go",   (object?)rule.Filter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@before", (object?)rule.FilterBeforeEscapes ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist alert rule {Id}", rule.Id);
        }
    }

    /// <summary>
    /// Imports a legacy alerts.json exactly once (when the table is empty and the
    /// file exists), then renames the file aside so it is never re-imported and
    /// the old FileSystemWatcher hot-reload path is fully retired.
    /// </summary>
    private void MigrateLegacyJsonIfPresent()
    {
        if (!File.Exists(_legacyJsonPath)) return;
        try
        {
            using (var conn = Open())
            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM alert_rules";
                if (Convert.ToInt64(count.ExecuteScalar()) > 0)
                {
                    // Table already populated — just archive the stale file.
                    ArchiveLegacyFile();
                    return;
                }
            }

            var json = File.ReadAllText(_legacyJsonPath);
            var dtos = JsonSerializer.Deserialize<List<AlertRuleDto>>(json, _jsonOpts) ?? [];
            int imported = 0;
            foreach (var dto in dtos)
            {
                try
                {
                    var rule = FromDto(dto);           // decrypts secrets
                    WriteRow(rule);                    // re-encrypts on write
                    imported++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Skipping unmigratable alert rule '{Name}' from alerts.json", dto.Name);
                }
            }
            _logger.LogInformation("Migrated {Count} alert rule(s) from alerts.json into the database", imported);
            ArchiveLegacyFile();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "alerts.json migration failed — leaving the file in place");
        }
    }

    private void ArchiveLegacyFile()
    {
        try
        {
            var archived = _legacyJsonPath + ".migrated";
            File.Move(_legacyJsonPath, archived, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rename alerts.json after migration");
        }
    }

    public void Dispose() { }

    // ── DTO mapping ───────────────────────────────────────────────────────────

    /// <summary>
    /// The definition of a rule as text, for a store of rules that are not in force (<see cref="AlertDraftStore"/>): all of it
    /// but the channels, so that no secret is ever in one.
    /// </summary>
    internal static string WriteDefinition(AlertRule rule)
    {
        var dto = ToDto(rule, static channel => channel);
        dto.Channels = null;
        return JsonSerializer.Serialize(dto, _jsonOpts);
    }

    internal static AlertRule ReadDefinition(string json)
    {
        var dto = JsonSerializer.Deserialize<AlertRuleDto>(json, _jsonOpts) ?? throw new JsonException("No rule in the row.");
        dto.Channels = null;
        return FromDto(dto, static channel => channel);
    }

    private AlertRule FromDto(AlertRuleDto d) => FromDto(d, UnprotectChannel);

    private static AlertRule FromDto(AlertRuleDto d, Func<AlertChannel, AlertChannel> unprotect) => new()
    {
        Id          = d.Id   ?? Guid.NewGuid().ToString("N")[..8],
        Name        = d.Name ?? "Unnamed",
        Enabled     = d.Enabled,
        Severity    = ParseEnum(d.Severity, AlertSeverity.Warning),
        Source      = ParseEnum(d.Source, AlertSource.Log),
        Comparator  = ParseEnum(d.Comparator, AlertComparator.GreaterOrEqual),
        Threshold   = d.Threshold,
        Window      = TimeSpan.FromSeconds(d.WindowSeconds   > 0 ? d.WindowSeconds   : 300),
        For         = TimeSpan.FromSeconds(d.ForSeconds      > 0 ? d.ForSeconds      : 0),
        Cooldown    = TimeSpan.FromSeconds(d.CooldownSeconds > 0 ? d.CooldownSeconds : 900),
        RepeatInterval = TimeSpan.FromSeconds(d.RepeatSeconds > 0 ? d.RepeatSeconds : 0),
        EscalateAfter  = TimeSpan.FromSeconds(d.EscalateSeconds > 0 ? d.EscalateSeconds : 0),
        Filter      = d.Filter,
        FilterBeforeEscapes = d.FilterBeforeEscapes,
        NoData      = d.NoData,
        Measure     = d.Measure is null ? null : new AlertMeasure
        {
            Kind     = ParseEnum(d.Measure.Kind, AlertMeasureKind.Count),
            Property = d.Measure.Property,
        },
        PerGroup    = d.PerGroup,
        MaxGroups   = Math.Clamp(d.MaxGroups > 0 ? d.MaxGroups : AlertRule.DefaultMaxGroups, 1, AlertRule.MaxGroupsLimit),
        Metric      = d.Metric,
        Aggregation = d.Aggregation,
        Quantile    = d.Quantile,
        GroupBy     = d.GroupBy,
        Labels      = d.Labels,
        Service     = d.Service,
        TraceMetric = ParseEnum(d.TraceMetric, TraceMetricKind.ErrorRatePct),
        TraceSearch = d.TraceSearch,
        Channels    = (d.Channels ?? []).Select(unprotect).ToList(),
        Template    = d.Template,
    };

    private AlertRuleDto ToDto(AlertRule r) => ToDto(r, ProtectChannel);

    private static AlertRuleDto ToDto(AlertRule r, Func<AlertChannel, AlertChannel> protect) => new()
    {
        Id              = r.Id,
        Name            = r.Name,
        Enabled         = r.Enabled,
        Severity        = r.Severity.ToString(),
        Source          = r.Source.ToString(),
        Comparator      = r.Comparator.ToString(),
        Threshold       = r.Threshold,
        WindowSeconds   = (int)r.Window.TotalSeconds,
        ForSeconds      = (int)r.For.TotalSeconds,
        CooldownSeconds = (int)r.Cooldown.TotalSeconds,
        RepeatSeconds   = (int)r.RepeatInterval.TotalSeconds,
        EscalateSeconds = (int)r.EscalateAfter.TotalSeconds,
        Filter          = r.Filter,
        NoData          = r.NoData,
        Measure         = r.Measure is null ? null : new AlertMeasureDto { Kind = r.Measure.Kind.ToString(), Property = r.Measure.Property },
        PerGroup        = r.PerGroup,
        MaxGroups       = r.MaxGroups,
        Metric          = r.Metric,
        Aggregation     = r.Aggregation,
        Quantile        = r.Quantile,
        GroupBy         = r.GroupBy,
        Labels          = r.Labels,
        Service         = r.Service,
        TraceMetric     = r.TraceMetric.ToString(),
        TraceSearch     = r.TraceSearch,
        Channels        = r.Channels.Select(protect).ToList(),
        Template        = r.Template,
    };

    private static T ParseEnum<T>(string? s, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(s, ignoreCase: true, out var v) ? v : fallback;

    // ── Channel secret encryption (at rest) ──────────────────────────────────────
    // Channel objects are init-only, so protecting/unprotecting produces a fresh copy.

    private AlertChannel ProtectChannel(AlertChannel ch) => Transform(ch, _protector.Protect);
    private AlertChannel UnprotectChannel(AlertChannel ch) => Transform(ch, ReadSecret);

    /// <summary>
    /// A stored secret's value; of one that cannot be decrypted, which <see cref="ISecretProtector.Unprotect"/>
    /// answers with an empty string, the stored text itself. An empty one would be written over it by the next
    /// save; this one passes through <see cref="ISecretProtector.Protect"/> unchanged, and is known for what it
    /// is (<see cref="AlertChannel.FindUnreadableSecrets"/>).
    /// </summary>
    private string ReadSecret(string? stored)
    {
        string value = _protector.Unprotect(stored);
        return value.Length == 0 && _protector.IsProtected(stored) ? stored! : value;
    }

    private static AlertChannel Transform(AlertChannel ch, Func<string?, string> f)
    {
        AlertChannel result = ch switch
        {
            TelegramChannel t => new TelegramChannel { ChatId = t.ChatId, BotToken = f(t.BotToken) },
            SmtpChannel s     => new SmtpChannel
            {
                Host = s.Host, Port = s.Port, UseSsl = s.UseSsl, Username = s.Username,
                Password = string.IsNullOrEmpty(s.Password) ? s.Password : f(s.Password),
                From = s.From, To = s.To,
            },
            WebhookChannel w  => new WebhookChannel
            {
                Url = w.Url,
                Headers = w.Headers?.ToDictionary(kv => kv.Key, kv => f(kv.Value)),
            },
            SlackChannel s     => new SlackChannel     { WebhookUrl = f(s.WebhookUrl) },
            DiscordChannel d   => new DiscordChannel   { WebhookUrl = f(d.WebhookUrl) },
            TeamsChannel tm    => new TeamsChannel     { WebhookUrl = f(tm.WebhookUrl) },
            PagerDutyChannel p => new PagerDutyChannel { RoutingKey = f(p.RoutingKey) },
            HttpFlowChannel hf => new HttpFlowChannel
            {
                Steps   = hf.Steps,   // non-secret (reference the {{secret.*}} placeholders, not the values)
                Secrets = hf.Secrets.ToDictionary(kv => kv.Key, kv => f(kv.Value)),
            },
            _ => ch,
        };
        result.EscalationOnly = ch.EscalationOnly;   // preserve the (non-secret) routing flags across the copy
        result.MinSeverity    = ch.MinSeverity;
        return result;
    }

    private bool HasPlaintextSecret(AlertChannel ch) => ch switch
    {
        TelegramChannel t  => IsPlaintext(t.BotToken),
        SmtpChannel s      => IsPlaintext(s.Password),
        WebhookChannel w   => w.Headers is not null && w.Headers.Values.Any(IsPlaintext),
        SlackChannel s     => IsPlaintext(s.WebhookUrl),
        DiscordChannel d   => IsPlaintext(d.WebhookUrl),
        TeamsChannel tm    => IsPlaintext(tm.WebhookUrl),
        PagerDutyChannel p => IsPlaintext(p.RoutingKey),
        HttpFlowChannel hf => hf.Secrets.Values.Any(IsPlaintext),
        _ => false,
    };
    private bool IsPlaintext(string? v) => !string.IsNullOrEmpty(v) && !_protector.IsProtected(v);
}

// ── DTO types for JSON serialisation ─────────────────────────────────────────

internal sealed class AlertRuleDto
{
    public string?              Id              { get; set; }
    public string?              Name            { get; set; }
    public bool                 Enabled         { get; set; } = true;
    public string?              Severity        { get; set; }
    public string?              Source          { get; set; }
    public string?              Comparator      { get; set; }
    public double               Threshold       { get; set; } = 1;
    public int                  WindowSeconds   { get; set; } = 300;
    public int                  ForSeconds      { get; set; }
    public int                  CooldownSeconds { get; set; } = 900;
    public int                  RepeatSeconds   { get; set; }
    public int                  EscalateSeconds { get; set; }
    public string?              Filter          { get; set; }
    /// <summary>Not in the row's data, but in a column of its own: <see cref="AlertRule.FilterBeforeEscapes"/>.</summary>
    [JsonIgnore]
    public string?              FilterBeforeEscapes { get; set; }
    public bool                 NoData          { get; set; }
    // Added with measures and groups: absent from every row written before them, and the
    // defaults are the rule as it was — a count, no groups.
    public AlertMeasureDto?     Measure         { get; set; }
    public bool                 PerGroup        { get; set; }
    public int                  MaxGroups       { get; set; } = AlertRule.DefaultMaxGroups;
    public string?              Metric          { get; set; }
    public string?              Aggregation     { get; set; }
    public double?              Quantile        { get; set; }
    public string[]?            GroupBy         { get; set; }
    public Dictionary<string,string>? Labels    { get; set; }
    public string?              Service         { get; set; }
    public string?              TraceMetric     { get; set; }
    /// <summary>
    /// Of a rule that counts traces, beside the filter and the measure a release without it reads
    /// (<see cref="AlertRule.TraceSearch"/>).
    /// </summary>
    public AlertTraceSearch?    TraceSearch     { get; set; }
    public List<AlertChannel>?  Channels        { get; set; }
    public string?              Template        { get; set; }
}

internal sealed class AlertMeasureDto
{
    public string?              Kind            { get; set; }
    public string?              Property        { get; set; }
}

// ── Polymorphic channel JSON converter ────────────────────────────────────────

internal sealed class AlertChannelConverter : JsonConverter<AlertChannel>
{
    public override AlertChannel? Read(ref Utf8JsonReader reader,
        Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc  = JsonDocument.ParseValue(ref reader);
        var root       = doc.RootElement;
        // JsonDocument.TryGetProperty is case-SENSITIVE and ignores the reader's
        // PropertyNameCaseInsensitive — so accept both the camelCase and PascalCase
        // spellings the serializer has produced across versions. Getting this wrong
        // sent every channel down the default branch and broke rule loading.
        var type = (root.TryGetProperty("type", out var tp) || root.TryGetProperty("Type", out tp))
            ? tp.GetString() : null;

        return (type?.ToLowerInvariant()) switch
        {
            "smtp"      => JsonSerializer.Deserialize<SmtpChannel>(root.GetRawText(), options),
            "telegram"  => JsonSerializer.Deserialize<TelegramChannel>(root.GetRawText(), options),
            "webhook"   => JsonSerializer.Deserialize<WebhookChannel>(root.GetRawText(), options),
            "slack"     => JsonSerializer.Deserialize<SlackChannel>(root.GetRawText(), options),
            "discord"   => JsonSerializer.Deserialize<DiscordChannel>(root.GetRawText(), options),
            "teams"     => JsonSerializer.Deserialize<TeamsChannel>(root.GetRawText(), options),
            "pagerduty" => JsonSerializer.Deserialize<PagerDutyChannel>(root.GetRawText(), options),
            "httpflow"  => JsonSerializer.Deserialize<HttpFlowChannel>(root.GetRawText(), options),
            // Unknown/absent type: fail loudly rather than silently coercing to a
            // WebhookChannel (whose required Url then throws a misleading error).
            _ => throw new JsonException(
                $"Alert channel has an unknown or missing 'type' ({type ?? "null"})."),
        };
    }

    public override void Write(Utf8JsonWriter writer,
        AlertChannel value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case WebhookChannel   wh: JsonSerializer.Serialize(writer, wh, options); break;
            case SmtpChannel      sm: JsonSerializer.Serialize(writer, sm, options); break;
            case TelegramChannel  tg: JsonSerializer.Serialize(writer, tg, options); break;
            case SlackChannel     sl: JsonSerializer.Serialize(writer, sl, options); break;
            case DiscordChannel   dc: JsonSerializer.Serialize(writer, dc, options); break;
            case TeamsChannel     tm: JsonSerializer.Serialize(writer, tm, options); break;
            case PagerDutyChannel pd: JsonSerializer.Serialize(writer, pd, options); break;
            case HttpFlowChannel  hf: JsonSerializer.Serialize(writer, hf, options); break;
            default: JsonSerializer.Serialize(writer, value, options); break;
        }
    }
}
