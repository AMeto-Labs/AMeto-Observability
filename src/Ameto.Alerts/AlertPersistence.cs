using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>
/// Durable storage for alert history, silences, and per-rule runtime state in the
/// shared <c>Ameto.db</c> SQLite database. Lets firing history, maintenance silences,
/// and cooldown/state survive a server restart. Thread-safe (writes serialize via lock).
/// </summary>
public sealed class AlertPersistence
{
    private const int HistoryRetentionDays = 30;

    private readonly string                    _connStr;
    private readonly ILogger<AlertPersistence> _logger;
    private readonly object                    _lock = new();

    public AlertPersistence(string dataDirectory, ILogger<AlertPersistence> logger)
    {
        _logger  = logger;
        _connStr = $"Data Source={Path.Combine(dataDirectory, "Ameto.db")}";
        InitTables();
    }

    // ── History ─────────────────────────────────────────────────────────────────

    public void AppendHistory(AlertHistoryEntry e)
    {
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_history (rule_id, rule_name, severity, state, value, threshold, at_ticks, group_id, group_label, note)
                VALUES (@id, @name, @sev, @state, @val, @thr, @at, @gid, @glabel, @note)
                """;
            cmd.Parameters.AddWithValue("@id",   e.RuleId);
            cmd.Parameters.AddWithValue("@name", e.RuleName);
            cmd.Parameters.AddWithValue("@sev",  (int)e.Severity);
            cmd.Parameters.AddWithValue("@state",(int)e.State);
            cmd.Parameters.AddWithValue("@val",  e.Value);
            cmd.Parameters.AddWithValue("@thr",  e.Threshold);
            cmd.Parameters.AddWithValue("@at",   e.At.UtcTicks);
            cmd.Parameters.AddWithValue("@gid",    (object?)e.GroupId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@glabel", (object?)e.Group ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@note",   (object?)e.Note ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to persist alert history"); }
    }

    public IReadOnlyList<AlertHistoryEntry> LoadHistory(int limit)
    {
        var list = new List<AlertHistoryEntry>(Math.Min(limit, 512));
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT rule_id, rule_name, severity, state, value, threshold, at_ticks, group_id, group_label, note FROM alert_history ORDER BY at_ticks DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new AlertHistoryEntry
                {
                    RuleId = r.GetString(0), RuleName = r.GetString(1),
                    Severity = (AlertSeverity)r.GetInt32(2), State = (AlertState)r.GetInt32(3),
                    Value = r.GetDouble(4), Threshold = r.GetDouble(5),
                    At = new DateTimeOffset(r.GetInt64(6), TimeSpan.Zero),
                    GroupId = r.IsDBNull(7) ? null : r.GetString(7),
                    Group   = r.IsDBNull(8) ? null : r.GetString(8),
                    Note    = r.IsDBNull(9) ? null : r.GetString(9),
                });
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to load alert history"); }
        return list;
    }

    private void PruneHistory()
    {
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM alert_history WHERE at_ticks < @cutoff";
            cmd.Parameters.AddWithValue("@cutoff", DateTimeOffset.UtcNow.AddDays(-HistoryRetentionDays).UtcTicks);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Alert history prune failed"); }
    }

    // ── Silences ──────────────────────────────────────────────────────────────

    public void UpsertSilence(AlertSilence s)
    {
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_silences (id, rule_id, reason, until_ticks, created_ticks, group_id, group_label)
                VALUES (@id, @rid, @reason, @until, @created, @gid, @glabel)
                ON CONFLICT(id) DO UPDATE SET rule_id=excluded.rule_id, reason=excluded.reason,
                    until_ticks=excluded.until_ticks, created_ticks=excluded.created_ticks,
                    group_id=excluded.group_id, group_label=excluded.group_label
                """;
            cmd.Parameters.AddWithValue("@id",      s.Id);
            cmd.Parameters.AddWithValue("@rid",     s.RuleId);
            cmd.Parameters.AddWithValue("@reason",  (object?)s.Reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@until",   s.Until.UtcTicks);
            cmd.Parameters.AddWithValue("@created", s.CreatedAt.UtcTicks);
            cmd.Parameters.AddWithValue("@gid",     (object?)s.GroupId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@glabel",  (object?)s.Group ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to persist silence"); }
    }

    public void DeleteSilence(string id)
    {
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM alert_silences WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to delete silence"); }
    }

    public IReadOnlyList<AlertSilence> LoadSilences()
    {
        var list = new List<AlertSilence>();
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT id, rule_id, reason, until_ticks, created_ticks, group_id, group_label FROM alert_silences";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new AlertSilence
                {
                    Id = r.GetString(0), RuleId = r.GetString(1),
                    Reason = r.IsDBNull(2) ? null : r.GetString(2),
                    Until = new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero),
                    CreatedAt = new DateTimeOffset(r.GetInt64(4), TimeSpan.Zero),
                    GroupId = r.IsDBNull(5) ? null : r.GetString(5),
                    Group   = r.IsDBNull(6) ? null : r.GetString(6),
                });
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to load silences"); }
        return list;
    }

    // ── Maintenance windows ─────────────────────────────────────────────────────

    public void UpsertMaintenance(MaintenanceWindow w)
    {
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO maintenance_windows (id, name, enabled, days_of_week, start_minute, duration_minutes, max_severity)
                VALUES (@id, @name, @en, @dow, @start, @dur, @sev)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name, enabled=excluded.enabled,
                    days_of_week=excluded.days_of_week, start_minute=excluded.start_minute,
                    duration_minutes=excluded.duration_minutes, max_severity=excluded.max_severity
                """;
            cmd.Parameters.AddWithValue("@id",    w.Id);
            cmd.Parameters.AddWithValue("@name",  w.Name);
            cmd.Parameters.AddWithValue("@en",    w.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@dow",   w.DaysOfWeek);
            cmd.Parameters.AddWithValue("@start", w.StartMinuteUtc);
            cmd.Parameters.AddWithValue("@dur",   w.DurationMinutes);
            cmd.Parameters.AddWithValue("@sev",   (object?)(w.MaxSeverity is { } s ? (int)s : (int?)null) ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to persist maintenance window"); }
    }

    public void DeleteMaintenance(string id)
    {
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM maintenance_windows WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to delete maintenance window"); }
    }

    public IReadOnlyList<MaintenanceWindow> LoadMaintenance()
    {
        var list = new List<MaintenanceWindow>();
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, enabled, days_of_week, start_minute, duration_minutes, max_severity FROM maintenance_windows";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new MaintenanceWindow
                {
                    Id = r.GetString(0), Name = r.GetString(1), Enabled = r.GetInt32(2) != 0,
                    DaysOfWeek = r.GetInt32(3), StartMinuteUtc = r.GetInt32(4), DurationMinutes = r.GetInt32(5),
                    MaxSeverity = r.IsDBNull(6) ? null : (AlertSeverity)r.GetInt32(6),
                });
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to load maintenance windows"); }
        return list;
    }

    // ── Per-rule state (cooldown / state continuity across restart) ─────────────

    /// <param name="evaluatedAt">
    /// When the rule was last evaluated — what a Pending rule's <c>For</c> credit is measured up to
    /// across a restart (#94). Null when unknown; a row written before the column existed reads as null.
    /// </param>
    /// <returns>False when the write failed; the error is logged.</returns>
    public bool SaveState(string ruleId, AlertState state, double lastValue,
        DateTimeOffset? pendingSince, DateTimeOffset? lastFired, DateTimeOffset? evaluatedAt = null)
    {
        if (SaveState(new AlertStateRow(ruleId, state, lastValue, pendingSince, lastFired, evaluatedAt), out var error)) return true;
        _logger.LogError(error, "Failed to persist alert state");
        return false;
    }

    /// <summary>
    /// A rule's own state, whole: every column of its row, the incident's — when it began firing, its
    /// acknowledgement, its escalation — with the rest.
    /// </summary>
    /// <param name="error">Why the write failed — not logged here: the caller says it (the evaluator, once a minute per rule).</param>
    public bool SaveState(AlertStateRow row, out Exception? error)
    {
        error = null;
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_state (rule_id, state, last_value, pending_ticks, fired_ticks, evaluated_ticks,
                                         firing_since_ticks, acked_ticks, acked_by, escalated,
                                         receiver_open, receivers_missed, receiver_open_at_ticks,
                                         receivers_reached, receivers_reached_at_ticks)
                VALUES (@id, @state, @val, @pend, @fired, @eval, @since, @acked, @by, @esc, @open, @missed, @eval, @reached, @eval)
                ON CONFLICT(rule_id) DO UPDATE SET state=excluded.state, last_value=excluded.last_value,
                    pending_ticks=excluded.pending_ticks, fired_ticks=excluded.fired_ticks,
                    evaluated_ticks=excluded.evaluated_ticks, firing_since_ticks=excluded.firing_since_ticks,
                    acked_ticks=excluded.acked_ticks, acked_by=excluded.acked_by, escalated=excluded.escalated,
                    receiver_open=excluded.receiver_open, receivers_missed=excluded.receivers_missed,
                    receiver_open_at_ticks=excluded.receiver_open_at_ticks,
                    receivers_reached=excluded.receivers_reached,
                    receivers_reached_at_ticks=excluded.receivers_reached_at_ticks
                """;
            cmd.Parameters.AddWithValue("@id",    row.RuleId);
            cmd.Parameters.AddWithValue("@state", (int)row.State);
            cmd.Parameters.AddWithValue("@val",   row.LastValue);
            cmd.Parameters.AddWithValue("@pend",  (object?)row.Pending?.UtcTicks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@fired", (object?)row.Fired?.UtcTicks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@eval",  (object?)row.Evaluated?.UtcTicks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@since", (object?)row.FiringSince?.UtcTicks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@acked", (object?)row.AckedAt?.UtcTicks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@by",    (object?)row.AckedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@esc",   row.Escalated ? 1 : 0);
            cmd.Parameters.AddWithValue("@open",    OpenColumn(row.Open));
            cmd.Parameters.AddWithValue("@missed",  ReceiversColumn(row.Missed));
            cmd.Parameters.AddWithValue("@reached", ReceiversColumn(row.Reached));
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex) { error = ex; return false; }
    }

    /// <summary>Removes a rule's own state — the rule is split by groups now, and its groups carry it.</summary>
    /// <returns>False when the delete failed; the error is logged.</returns>
    public bool DeleteState(string ruleId)
    {
        if (DeleteState(ruleId, out var error)) return true;
        _logger.LogError(error, "Failed to delete alert state");
        return false;
    }

    /// <summary>As the overload above, with the error given back, not logged: the caller says it (the evaluator, once a minute per rule).</summary>
    public bool DeleteState(string ruleId, out Exception? error)
    {
        error = null;
        lock (_lock)
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM alert_state WHERE rule_id = @id";
            cmd.Parameters.AddWithValue("@id", ruleId);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex) { error = ex; return false; }
    }

    public IReadOnlyList<AlertStateRow> LoadStates()
    {
        var list = new List<AlertStateRow>();
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                SELECT rule_id, state, last_value, pending_ticks, fired_ticks, evaluated_ticks,
                       firing_since_ticks, acked_ticks, acked_by, escalated,
                       receiver_open, receivers_missed, receiver_open_at_ticks, receivers_reached, receivers_reached_at_ticks
                FROM alert_state
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var (open, missed, reached) = OpenOf(r, at: 10, evaluated: 5);
                list.Add(new AlertStateRow(
                    r.GetString(0), (AlertState)r.GetInt32(1), r.GetDouble(2),
                    TimeAt(r, 3), TimeAt(r, 4), TimeAt(r, 5),
                    FiringSince: TimeAt(r, 6), AckedAt: TimeAt(r, 7),
                    AckedBy: r.IsDBNull(8) ? null : r.GetString(8), Escalated: r.GetInt64(9) != 0,
                    Open: open, Missed: missed, Reached: reached));
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to load alert states"); }
        return list;

        static DateTimeOffset? TimeAt(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : new DateTimeOffset(r.GetInt64(i), TimeSpan.Zero);
    }

    // ── What the receivers hold of an incident (#204) ───────────────────────────

    private static object OpenColumn(bool? open) => open is { } o ? (o ? 1 : 0) : DBNull.Value;

    private static object ReceiversColumn(IReadOnlySet<string>? receivers) =>
        receivers is { Count: > 0 } ? string.Join(',', receivers.Order(StringComparer.Ordinal)) : DBNull.Value;

    /// <summary>
    /// A row's <c>receiver_open</c> and <c>receivers_missed</c>, the first of three columns at
    /// <paramref name="at"/> — unknown, null, when the row was last written by a build that does not know
    /// them: every write of one that does stamps them with the row's own <c>evaluated_ticks</c>
    /// (<c>receiver_open_at_ticks</c>), and an earlier build's write moves that time and leaves the stamp.
    ///
    /// <para>The stamp tells only a row that build wrote. It writes a firing one when its state changes
    /// and at its escalation, not for a re-send: an incident muted whole here, whose re-send an earlier
    /// build sent after a rollback, reads as one nothing went out of, and its close keeps to a silence.
    /// Nothing in the row tells it.</para>
    ///
    /// <para>The two columns after them are <c>receivers_reached</c> and its own stamp: the release that
    /// brought the three before knows nothing of these, and its write renews the other stamp only.</para>
    /// </summary>
    private static (bool? Open, IReadOnlySet<string>? Missed, IReadOnlySet<string>? Reached) OpenOf(SqliteDataReader r, int at, int evaluated)
    {
        if (r.IsDBNull(at) || !Stamped(at + 2)) return (null, null, null);
        return (r.GetInt64(at) != 0, Receivers(at + 1), Stamped(at + 4) ? Receivers(at + 3) : null);

        bool Stamped(int i) => !r.IsDBNull(i) && !r.IsDBNull(evaluated) && r.GetInt64(i) == r.GetInt64(evaluated);
        IReadOnlySet<string>? Receivers(int i) =>
            r.IsDBNull(i) ? null : new HashSet<string>(r.GetString(i).Split(','), StringComparer.Ordinal);
    }

    // ── Per-group state (rules split by groups) ─────────────────────────────────

    /// <summary>
    /// Writes the given groups' states of one rule in one transaction — a check writes every group
    /// it changed (and every Pending one, for its <c>For</c> credit across a restart) at once, not a
    /// connection per group. A row's key is written with the row, and not again: a group's row holds
    /// the key it was first written with — a log or a metric group's whole, which its id is the hash
    /// of (<see cref="AlertGroup.Of"/>) — whatever key a later write of the group gives. Every other
    /// column is the row's as given, its mark as forgotten (<see cref="AlertGroupStateRow.ForgottenBy"/>)
    /// too: the write of a group a rule tracks clears the mark. False when the write failed (the
    /// error is logged).
    /// </summary>
    public bool SaveGroupStates(string ruleId, IReadOnlyList<AlertGroupStateRow> rows) =>
        ApplyGroupStates(ruleId, [], rows);

    /// <summary>As <see cref="SaveGroupStates(string, IReadOnlyList{AlertGroupStateRow})"/>, with the error given back, not logged.</summary>
    public bool SaveGroupStates(string ruleId, IReadOnlyList<AlertGroupStateRow> rows, out Exception? error) =>
        ApplyGroupStates(ruleId, [], rows, deleteAll: false, keepOnly: null, out error);

    /// <summary>
    /// What one check did to a rule's rows, as one transaction: the rows of <paramref name="deletes"/>
    /// go — groups it forgot, rows to be written whole again; every row of the rule with
    /// <paramref name="deleteAll"/> — and then <paramref name="rows"/> are written as
    /// <see cref="SaveGroupStates"/> writes them. A group forgotten and taken in again by the check
    /// gets a row of its own, with its key. All of it, or none: false when it failed (the error is
    /// logged), and nothing of it is on disk.
    /// </summary>
    public bool ApplyGroupStates(
        string ruleId, IReadOnlyCollection<string> deletes, IReadOnlyList<AlertGroupStateRow> rows, bool deleteAll = false)
    {
        if (ApplyGroupStates(ruleId, deletes, rows, deleteAll, keepOnly: null, out var error)) return true;
        _logger.LogError(error, "Failed to persist alert group states");
        return false;
    }

    /// <summary>
    /// As the overload above, with the error given back, not logged — the caller says it (the
    /// evaluator, once a minute per rule) — and, with <paramref name="keepOnly"/>, every row of the rule
    /// whose group is not in it deleted with <paramref name="deletes"/>: the rows of groups forgotten
    /// while the writes failed, past the number of them remembered one by one.
    /// </summary>
    public bool ApplyGroupStates(
        string ruleId, IReadOnlyCollection<string> deletes, IReadOnlyList<AlertGroupStateRow> rows, bool deleteAll,
        IReadOnlySet<string>? keepOnly, out Exception? error)
    {
        error = null;
        if (rows.Count == 0 && deletes.Count == 0 && !deleteAll && keepOnly is null) return true;
        lock (_lock)
        try
        {
            using var conn = Open();
            using var tx   = conn.BeginTransaction();
            if (deleteAll || deletes.Count > 0 || keepOnly is not null)
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.Parameters.AddWithValue("@rid", ruleId);
                if (deleteAll)
                {
                    del.CommandText = "DELETE FROM alert_group_state WHERE rule_id = @rid";
                    del.ExecuteNonQuery();
                }
                else
                {
                    var ids = new HashSet<string>(deletes, StringComparer.Ordinal);
                    if (keepOnly is not null)
                    {
                        del.CommandText = "SELECT group_id FROM alert_group_state WHERE rule_id = @rid";
                        using var r = del.ExecuteReader();
                        while (r.Read())
                            if (r.GetString(0) is var id && !keepOnly.Contains(id)) ids.Add(id);
                    }
                    del.CommandText = "DELETE FROM alert_group_state WHERE rule_id = @rid AND group_id = @gid";
                    var pDel = del.Parameters.Add("@gid", SqliteType.Text);
                    foreach (var id in ids) { pDel.Value = id; del.ExecuteNonQuery(); }
                }
            }

            using var cmd  = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO alert_group_state (rule_id, group_id, key_json, state, last_value, pending_ticks, fired_ticks,
                                               evaluated_ticks, firing_since_ticks, seen_ticks, acked_ticks, acked_by, escalated,
                                               definition_hash, forgotten_by, receiver_open, receivers_missed, receiver_open_at_ticks,
                                               receivers_reached, receivers_reached_at_ticks)
                VALUES (@rid, @gid, @key, @state, @val, @pend, @fired, @eval, @since, @seen, @acked, @ackedBy, @esc, @def, @fby,
                        @open, @missed, @eval, @reached, @eval)
                ON CONFLICT(rule_id, group_id) DO UPDATE SET state=excluded.state,
                    last_value=excluded.last_value, pending_ticks=excluded.pending_ticks, fired_ticks=excluded.fired_ticks,
                    evaluated_ticks=excluded.evaluated_ticks, firing_since_ticks=excluded.firing_since_ticks,
                    seen_ticks=excluded.seen_ticks, acked_ticks=excluded.acked_ticks, acked_by=excluded.acked_by,
                    escalated=excluded.escalated, definition_hash=excluded.definition_hash,
                    forgotten_by=excluded.forgotten_by, receiver_open=excluded.receiver_open,
                    receivers_missed=excluded.receivers_missed, receiver_open_at_ticks=excluded.receiver_open_at_ticks,
                    receivers_reached=excluded.receivers_reached,
                    receivers_reached_at_ticks=excluded.receivers_reached_at_ticks
                """;
            var pRid = cmd.Parameters.Add("@rid", SqliteType.Text);
            var pGid = cmd.Parameters.Add("@gid", SqliteType.Text);
            var pKey = cmd.Parameters.Add("@key", SqliteType.Text);
            var pSt  = cmd.Parameters.Add("@state", SqliteType.Integer);
            var pVal = cmd.Parameters.Add("@val", SqliteType.Real);
            var pPen = cmd.Parameters.Add("@pend", SqliteType.Integer);
            var pFir = cmd.Parameters.Add("@fired", SqliteType.Integer);
            var pEva = cmd.Parameters.Add("@eval", SqliteType.Integer);
            var pSin = cmd.Parameters.Add("@since", SqliteType.Integer);
            var pSee = cmd.Parameters.Add("@seen", SqliteType.Integer);
            var pAck = cmd.Parameters.Add("@acked", SqliteType.Integer);
            var pBy  = cmd.Parameters.Add("@ackedBy", SqliteType.Text);
            var pEsc = cmd.Parameters.Add("@esc", SqliteType.Integer);
            var pDef = cmd.Parameters.Add("@def", SqliteType.Text);
            var pFby = cmd.Parameters.Add("@fby", SqliteType.Text);
            var pOpn = cmd.Parameters.Add("@open", SqliteType.Integer);
            var pMis = cmd.Parameters.Add("@missed", SqliteType.Text);
            var pRea = cmd.Parameters.Add("@reached", SqliteType.Text);
            foreach (var r in rows)
            {
                pAck.Value = Ticks(r.AckedAt);
                pBy.Value  = (object?)r.AckedBy ?? DBNull.Value;
                pEsc.Value = r.Escalated ? 1 : 0;
                pDef.Value = (object?)r.Definition ?? DBNull.Value;
                pFby.Value = (object?)r.ForgottenBy ?? DBNull.Value;
                pOpn.Value = OpenColumn(r.Open);
                pMis.Value = ReceiversColumn(r.Missed);
                pRea.Value = ReceiversColumn(r.Reached);
                pRid.Value = ruleId;
                pGid.Value = r.GroupId;
                pKey.Value = System.Text.Json.JsonSerializer.Serialize(r.Key);
                pSt.Value  = (int)r.State;
                pVal.Value = double.IsFinite(r.LastValue) ? r.LastValue : 0d;
                pPen.Value = Ticks(r.PendingSince);
                pFir.Value = Ticks(r.LastFiredAt);
                pEva.Value = Ticks(r.EvaluatedAt);
                pSin.Value = Ticks(r.FiringSince);
                pSee.Value = Ticks(r.LastSeen);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
        catch (Exception ex) { error = ex; return false; }

        static object Ticks(DateTimeOffset? t) => (object?)t?.UtcTicks ?? DBNull.Value;
    }

    /// <summary>
    /// Removes groups of one rule — the ones it forgot; all of them when <paramref name="groupIds"/> is
    /// null. False when it failed (the error is logged).
    /// </summary>
    public bool DeleteGroupStates(string ruleId, IReadOnlyCollection<string>? groupIds = null)
    {
        if (DeleteGroupStates(ruleId, groupIds, out var error)) return true;
        _logger.LogError(error, "Failed to delete alert group states");
        return false;
    }

    /// <summary>As the overload above, with the error given back, not logged: the caller says it (the evaluator, once a minute per rule).</summary>
    public bool DeleteGroupStates(string ruleId, IReadOnlyCollection<string>? groupIds, out Exception? error)
    {
        error = null;
        if (groupIds is { Count: 0 }) return true;
        lock (_lock)
        try
        {
            using var conn = Open();
            using var tx   = conn.BeginTransaction();
            using var cmd  = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@rid", ruleId);
            if (groupIds is null)
            {
                cmd.CommandText = "DELETE FROM alert_group_state WHERE rule_id = @rid";
                cmd.ExecuteNonQuery();
            }
            else
            {
                cmd.CommandText = "DELETE FROM alert_group_state WHERE rule_id = @rid AND group_id = @gid";
                var pGid = cmd.Parameters.Add("@gid", SqliteType.Text);
                foreach (var id in groupIds) { pGid.Value = id; cmd.ExecuteNonQuery(); }
            }
            tx.Commit();
            return true;
        }
        catch (Exception ex) { error = ex; return false; }
    }

    /// <param name="unreadable">Where the rows whose key cannot be read go, by their rule and group:
    /// such a row — written by a later build, or damaged — is skipped, and said in the log with them.</param>
    public IReadOnlyList<(string RuleId, AlertGroupStateRow Row)> LoadGroupStates(
        ICollection<(string RuleId, string GroupId)>? unreadable = null)
    {
        var list = new List<(string, AlertGroupStateRow)>();
        try
        {
            using var conn = Open();
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = """
                SELECT rule_id, group_id, key_json, state, last_value, pending_ticks, fired_ticks, evaluated_ticks,
                       firing_since_ticks, seen_ticks, acked_ticks, acked_by, escalated, definition_hash, forgotten_by,
                       receiver_open, receivers_missed, receiver_open_at_ticks, receivers_reached, receivers_reached_at_ticks
                FROM alert_group_state
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    var key = System.Text.Json.JsonSerializer.Deserialize<string?[]>(r.GetString(2)) ?? [];
                    var (open, missed, reached) = OpenOf(r, at: 15, evaluated: 7);
                    list.Add((r.GetString(0), new AlertGroupStateRow(
                        r.GetString(1), key, (AlertState)r.GetInt32(3), r.GetDouble(4),
                        At(r, 5), At(r, 6), At(r, 7), At(r, 8), At(r, 9),
                        At(r, 10), r.IsDBNull(11) ? null : r.GetString(11), !r.IsDBNull(12) && r.GetInt32(12) != 0,
                        r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14), open, missed, reached)));
                }
                catch (Exception ex)
                {
                    string rule = Text(r, 0), group = Text(r, 1);
                    unreadable?.Add((rule, group));
                    _logger.LogError(ex,
                        "Alert rule {Rule}: the stored state of its group {Group} cannot be read and is skipped; "
                      + "the group, taken in again by a check, replaces it", rule, group);
                }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to load alert group states"); }
        return list;

        static DateTimeOffset? At(SqliteDataReader r, int i) =>
            r.IsDBNull(i) ? null : new DateTimeOffset(r.GetInt64(i), TimeSpan.Zero);

        // The rule and group ids are TEXT NOT NULL, read as such above; whatever else a damaged row
        // holds there is named as it reads.
        static string Text(SqliteDataReader r, int i)
        {
            try { return r.IsDBNull(i) ? "(none)" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"; }
            catch (Exception) { return "(unreadable)"; }
        }
    }

    // ── Setup ─────────────────────────────────────────────────────────────────

    private void InitTables()
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS alert_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                rule_id TEXT NOT NULL, rule_name TEXT NOT NULL,
                severity INTEGER NOT NULL, state INTEGER NOT NULL,
                value REAL NOT NULL, threshold REAL NOT NULL, at_ticks INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_alert_history_at ON alert_history(at_ticks);
            CREATE TABLE IF NOT EXISTS alert_silences (
                id TEXT PRIMARY KEY, rule_id TEXT NOT NULL, reason TEXT,
                until_ticks INTEGER NOT NULL, created_ticks INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS alert_state (
                rule_id TEXT PRIMARY KEY, state INTEGER NOT NULL, last_value REAL NOT NULL,
                pending_ticks INTEGER, fired_ticks INTEGER, evaluated_ticks INTEGER);
            CREATE TABLE IF NOT EXISTS maintenance_windows (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER NOT NULL,
                days_of_week INTEGER NOT NULL, start_minute INTEGER NOT NULL,
                duration_minutes INTEGER NOT NULL, max_severity INTEGER);
            CREATE TABLE IF NOT EXISTS alert_group_state (
                rule_id TEXT NOT NULL, group_id TEXT NOT NULL, key_json TEXT NOT NULL,
                state INTEGER NOT NULL, last_value REAL NOT NULL,
                pending_ticks INTEGER, fired_ticks INTEGER, evaluated_ticks INTEGER,
                firing_since_ticks INTEGER, seen_ticks INTEGER,
                acked_ticks INTEGER, acked_by TEXT, escalated INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (rule_id, group_id));
            """;
        cmd.ExecuteNonQuery();

        // Columns added after a table was first created — idempotent, as AuthDatabase.MigrateSchema
        // does it: the ALTER fails on a database that already has the column, and that is the only
        // failure it can have here. CREATE TABLE above already carries evaluated_ticks for a new
        // database; the group columns come from these ALTERs alone, for a new database and an old one.
        //
        // evaluated_ticks (#94): when a rule was last evaluated, so a Pending rule's For credit
        // survives a restart — the downtime is excluded, what was seen before it is kept. Nullable:
        // a row written before the column existed reads as "unknown", and the clock restarts.
        //
        // group_id / group_label: the group a history entry or a silence belongs to, for a rule split
        // by groups. Null on every row written before them — a whole-rule entry, which is what they were.
        AddColumn(conn, "alert_state",    "evaluated_ticks INTEGER");
        AddColumn(conn, "alert_history",  "group_id TEXT");
        AddColumn(conn, "alert_history",  "group_label TEXT");
        AddColumn(conn, "alert_silences", "group_id TEXT");
        AddColumn(conn, "alert_silences", "group_label TEXT");
        // A group's acknowledgement and escalation, so neither is lost at a restart (a table an
        // earlier build of the group feature created lacks them).
        AddColumn(conn, "alert_group_state", "acked_ticks INTEGER");
        AddColumn(conn, "alert_group_state", "acked_by TEXT");
        AddColumn(conn, "alert_group_state", "escalated INTEGER NOT NULL DEFAULT 0");
        // The definition a group was tracked under, hashed (AlertEvaluator.GroupDefinition), so a
        // restart sees an edit no check saw before the stop. Null on a row an earlier build wrote:
        // such a group is taken as tracked under the rule as it is stored.
        AddColumn(conn, "alert_group_state", "definition_hash TEXT");
        // A rule's own incident, as a group's is kept: when it began firing, its acknowledgement and
        // its escalation (#180). Null and 0 on a row an earlier build wrote — and left as they were by
        // an earlier build's write over a row this one wrote, which names none of them; the evaluator
        // takes them back only with the incident they were written with (AlertEvaluator.LoadFromDb).
        AddColumn(conn, "alert_state", "firing_since_ticks INTEGER");
        AddColumn(conn, "alert_state", "acked_ticks INTEGER");
        AddColumn(conn, "alert_state", "acked_by TEXT");
        AddColumn(conn, "alert_state", "escalated INTEGER NOT NULL DEFAULT 0");
        // Why a resolve that the rule's own check did not decide happened — "group forgotten by X",
        // "rule changed", "rule disabled", "rule deleted" (#202). Null on every entry written before
        // it, and on every other entry.
        AddColumn(conn, "alert_history", "note TEXT");
        // A group an operator forgot (#202), by the login that did — "" when none was known: the row
        // is kept, with the group's last state, until the rule's next check that reads its window
        // sends the group's close and deletes it. Null on every other row. An earlier build reads
        // such a row as a group it tracks, and its write of the group leaves the mark as it is
        // (AlertEvaluator.LoadFromDb).
        AddColumn(conn, "alert_group_state", "forgotten_by TEXT");
        // Whether a receiver holds the incident open — a notice of it was handed to a channel, and no
        // close since (#204) — the rule's receivers known to have been handed nothing of it, by hash,
        // and the evaluated_ticks they were written with (OpenOf). Null on a row an earlier build
        // wrote; one it wrote over a row this build wrote leaves all three as they were, and is told
        // by the last.
        foreach (var table in (string[])["alert_state", "alert_group_state"])
        {
            AddColumn(conn, table, "receiver_open INTEGER");
            AddColumn(conn, table, "receivers_missed TEXT");
            AddColumn(conn, table, "receiver_open_at_ticks INTEGER");
            // The receivers known to have been handed something of it, by hash, with a stamp of their
            // own: the release that brought the three columns above writes those without these.
            AddColumn(conn, table, "receivers_reached TEXT");
            AddColumn(conn, table, "receivers_reached_at_ticks INTEGER");
        }

        PruneHistory();
    }

    private static void AddColumn(SqliteConnection conn, string table, string column)
    {
        try
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column}";
            alter.ExecuteNonQuery();
        }
        catch (SqliteException) { /* column already exists */ }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        using var wal = conn.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL;";
        wal.ExecuteNonQuery();
        return conn;
    }
}

/// <summary>A rule's own state — a rule not split by groups — as <c>alert_state</c> holds it.</summary>
/// <param name="Pending">When the rule's condition began to hold: the start of its Pending, kept while it fires.</param>
/// <param name="Fired">When it was last notified: its first notification, or the last re-send.</param>
/// <param name="Evaluated">When it was last evaluated, for a Pending rule's <c>For</c> credit across a restart (#94).</param>
/// <param name="FiringSince">When its firing incident began, so its escalation is counted from then across a restart, not from it.</param>
/// <param name="AckedAt">When that incident was acknowledged — kept across a restart, so an acknowledged rule is not
/// re-sent and escalated at the first check after one.</param>
/// <param name="Escalated">Whether that incident has been escalated — kept for the same reason.</param>
/// <param name="Open">Whether a receiver has the incident open: a notice of it was handed to a channel, and no close since
/// (#204). Null when not known — a row an earlier build wrote.</param>
/// <param name="Missed">The rule's receivers known to have been handed nothing of it, by hash; null when there are none.</param>
/// <param name="Reached">The receivers known to have been handed something of it, by hash; null when none is known.</param>
public sealed record AlertStateRow(
    string          RuleId,
    AlertState      State,
    double          LastValue,
    DateTimeOffset? Pending,
    DateTimeOffset? Fired,
    DateTimeOffset? Evaluated,
    DateTimeOffset? FiringSince = null,
    DateTimeOffset? AckedAt     = null,
    string?         AckedBy     = null,
    bool            Escalated   = false,
    bool?           Open        = null,
    IReadOnlySet<string>? Missed = null,
    IReadOnlySet<string>? Reached = null);

/// <summary>One group's state of a rule split by groups, as <c>alert_group_state</c> holds it.</summary>
/// <param name="AckedAt">When the group's firing incident was acknowledged — kept across a restart,
/// so an acknowledged group is not re-sent and escalated at the first check after one.</param>
/// <param name="Escalated">Whether the incident has been escalated — kept for the same reason.</param>
/// <param name="Definition">The hash of the rule's definition the group was tracked under
/// (<c>AlertEvaluator.GroupDefinition</c>); null on a row an earlier build wrote.</param>
/// <param name="ForgottenBy">Set when an operator forgot the group (#202) — the login, or "" when none was
/// known: the row holds the group's last state until the rule's next check that reads its window
/// closes it and deletes the row. Null for a group the rule tracks.</param>
/// <param name="Open">Whether a receiver has the group's incident open, as <see cref="AlertStateRow.Open"/>.</param>
/// <param name="Missed">The rule's receivers known to have been handed nothing of it, as <see cref="AlertStateRow.Missed"/>.</param>
/// <param name="Reached">The receivers known to have been handed something of it, as <see cref="AlertStateRow.Reached"/>.</param>
public sealed record AlertGroupStateRow(
    string                 GroupId,
    IReadOnlyList<string?> Key,
    AlertState             State,
    double                 LastValue,
    DateTimeOffset?        PendingSince,
    DateTimeOffset?        LastFiredAt,
    DateTimeOffset?        EvaluatedAt,
    DateTimeOffset?        FiringSince,
    DateTimeOffset?        LastSeen,
    DateTimeOffset?        AckedAt    = null,
    string?                AckedBy    = null,
    bool                   Escalated  = false,
    string?                Definition = null,
    string?                ForgottenBy = null,
    bool?                  Open       = null,
    IReadOnlySet<string>?  Missed     = null,
    IReadOnlySet<string>?  Reached    = null);
