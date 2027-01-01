using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Tracing.TraceQL;

namespace Ameto.Server;

/// <summary>
/// The alert evaluator's search slots are the server's own: a rule's read of the log store waits in
/// the same queue, for the same slots, under the same budget as a search from the Logs page.
/// </summary>
internal sealed class QueryGuardAlertGate(QueryGuard guard) : IAlertSearchGate
{
    public TimeSpan Budget => guard.Timeout;

    public async ValueTask<IDisposable?> TryEnterAsync(TimeSpan wait, CancellationToken ct)
    {
        QueryGuard.Lease? lease;
        QueryGuard.Claim? claim = null;
        try { lease = await guard.TryEnterAsync(wait, ct, out claim); }
        catch
        {
            claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
            throw;
        }
        return lease is { } taken ? new Slot(taken) : null;
    }

    private sealed class Slot(QueryGuard.Lease lease) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) lease.Dispose();
        }
    }
}

public static class AlertEndpointMapper
{
    /// <summary>
    /// Alert rules CRUD + live state, history, silences, and condition preview.
    ///   GET/POST/PUT/DELETE /api/alerts[/{id}]
    ///   GET  /api/alerts/state
    ///   GET  /api/alerts/history
    ///   GET/POST/DELETE /api/alerts/silences[/{id}]
    ///   POST /api/alerts/preview     (with `range`: the history check)
    ///   POST /api/alerts/validate    (the editor's check while typing)
    ///   POST /api/alerts/draft       (a rule from what the Logs page shows)
    ///
    /// Three privilege tiers rather than one:
    ///   read   (any signed-in user) — state, history, and the redacted rule list.
    ///   ops    (manager+)           — silences, maintenance windows, acknowledgements.
    ///   manage (admin)              — anything that writes a rule, because a rule owns its
    ///                                 channels: they hold credentials and they name the
    ///                                 outbound destination the server will dial. Handing
    ///                                 that to a read-only role makes the server a proxy
    ///                                 into its own network and a courier for its secrets.
    /// </summary>
    public static void MapAlertEndpoints(this WebApplication app)
    {
        var group  = app.MapGroup("/api/alerts").RequireAuthorization();
        var ops    = app.MapGroup("/api/alerts").RequireAuthorization(AuthServiceExtensions.PolicyManager);
        var manage = app.MapGroup("/api/alerts").RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        // ── Live state / history (literal segments before {id}) ─────────────────
        // A group's key is data from the rule's source — a service, a route, a property's value —
        // so it is shown only to a user who may view that source; anyone else sees how many
        // groups there are and how many fire, as every reader always saw the rule's own state. So
        // are the words of a filter's fault that failed its checks (AlertSkip.Error): they give the
        // length of a value the filter met. Anyone else sees that the checks fail.
        group.MapGet("/state", async (AlertEvaluator ev, AlertRuleStore store, HttpContext ctx, IAuthorizationService auth) =>
        {
            var view = await ViewableSourcesAsync(auth, ctx.User);
            return Results.Ok(ev.GetStates().Select(s => StateFor(s, store.GetById(s.RuleId), view)));
        });

        group.MapGet("/history", async (AlertEvaluator ev, AlertRuleStore store, HttpContext ctx, IAuthorizationService auth, int? limit) =>
        {
            var view = await ViewableSourcesAsync(auth, ctx.User);
            return Results.Ok(ev.GetHistory(Math.Clamp(limit ?? 200, 1, 2000))
                .Select(h => h.GroupId is null || MayView(store.GetById(h.RuleId), view) ? h : WithoutGroup(h)));
        });

        // ── Silences ────────────────────────────────────────────────────────────
        group.MapGet("/silences", async (AlertEvaluator ev, AlertRuleStore store, HttpContext ctx, IAuthorizationService auth) =>
        {
            var view = await ViewableSourcesAsync(auth, ctx.User);
            return Results.Ok(ev.GetSilences()
                .Select(s => s.GroupId is null || MayView(store.GetById(s.RuleId), view) ? s : WithoutGroup(s)));
        });

        ops.MapPost("/silences", async (SilenceRequest req, AlertEvaluator ev, AlertRuleStore store, HttpContext ctx, IAuthorizationService auth) =>
        {
            if (string.IsNullOrWhiteSpace(req.RuleId) || req.Minutes <= 0)
                return Results.BadRequest("ruleId and positive minutes required");

            // One group of a rule split by groups: named by its id, which the rule must be tracking.
            string? groupLabel = null;
            if (!string.IsNullOrEmpty(req.Group))
            {
                if (!await MayNameGroupsAsync(auth, ctx.User, store.GetById(req.RuleId!))) return GroupsNotYours();
                groupLabel = ev.GroupLabel(req.RuleId!, req.Group);
                if (groupLabel is null) return Results.BadRequest("The rule tracks no such group.");
            }

            var s = ev.AddSilence(new AlertSilence
            {
                Id      = Guid.NewGuid().ToString("N")[..8],
                RuleId  = req.RuleId!,
                Reason  = req.Reason,
                Until   = DateTimeOffset.UtcNow.AddMinutes(req.Minutes),
                GroupId = string.IsNullOrEmpty(req.Group) ? null : req.Group,
                Group   = groupLabel,
            });
            return Results.Ok(s);
        });

        ops.MapDelete("/silences/{id}", (string id, AlertEvaluator ev) =>
            ev.RemoveSilence(id) ? Results.NoContent() : Results.NotFound());

        // ── Maintenance windows (scheduled recurring silences) ──────────────────
        group.MapGet("/maintenance", (AlertEvaluator ev) => Results.Ok(ev.GetMaintenance()));

        ops.MapPost("/maintenance", (HttpContext ctx, MaintenanceRequest req, AlertEvaluator ev) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest("name is required");
            var w = BuildMaintenance(null, req);
            ev.UpsertMaintenance(w);
            // Location is an address the caller may follow, so it needs the deployment prefix;
            // Results.Created takes the string as given. PathBase is empty at the root.
            return Results.Created(ctx.AppUrl($"/api/alerts/maintenance/{w.Id}"), w);
        });

        ops.MapPut("/maintenance/{id}", (string id, MaintenanceRequest req, AlertEvaluator ev) =>
        {
            ev.UpsertMaintenance(BuildMaintenance(id, req));
            return Results.Ok(BuildMaintenance(id, req));
        });

        ops.MapDelete("/maintenance/{id}", (string id, AlertEvaluator ev) =>
            ev.RemoveMaintenance(id) ? Results.NoContent() : Results.NotFound());

        // ── Preview: evaluate the condition value right now ─────────────────────
        // No stored rule is passed, so no masked secret can resolve here; preview
        // only evaluates the condition and never dispatches to a channel.
        //
        // The value comes from the evaluator's own reading of the window (ReadAsync) — the one a
        // check acts on — under a search slot of the preview's own. With `range`, the rule is also
        // replayed over that much history (BacktestAsync), every point read the same way. The stored
        // rule is asked for one thing, the text its filter had (FilterMeant).
        manage.MapPost("/preview", async (AlertRuleUpsertRequest req, AlertEvaluator ev, AlertRuleStore store, HttpContext ctx, CancellationToken ct) =>
        {
            if (!string.IsNullOrEmpty(req.Id)) req.Filter = FilterMeant(req, store.GetById(req.Id));
            if (!TryBuildRule(req.Id, req, null, validateAll: true, out var rule, out var error, out var field))
                return Results.BadRequest(new { error, field });

            TimeSpan? range = null;
            if (!string.IsNullOrEmpty(req.Range))
            {
                if (!TryParseRange(req.Range, out var r))
                    return Results.BadRequest(new { error = "range is one of 1h, 6h, 24h and 7d.", field = "range" });
                range = r;
            }

            var reading = await ev.PreviewReadingAsync(rule, ct);

            // The store the rule reads cannot answer truly (#95): closed, still loading its cold
            // tier, or degraded — done loading without having reached everything on disk (#94),
            // which the evaluator skips unless Ameto:Alerts:EvaluateOnDegradedStore says otherwise.
            // A preview of 0 would say "would not fire" about a number nobody measured.
            if (reading.Availability != QueryAvailability.Available)
                return StoreCannotAnswer(ctx, rule, reading.Availability);
            if (reading.Busy) return Busy(ctx);
            if (reading.Error is { } readError) return Results.BadRequest(new { error = readError, field = "filter" });
            // A span read past the rule's budget: a check would pass the rule by (skipped: budget).
            if (reading.OutOfTime)
                return Results.Json(
                    new { error = "Reading the rule's spans took longer than a check may spend on one rule. "
                                + "A narrower filter or a shorter window reads fewer spans." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            // Available, and value null: the window holds no finite value, so there is no verdict —
            // as the evaluator, which leaves such a rule's state alone (#92). The client prints "no data",
            // or "no verdict" for a read that could not decide (partial, or outsideAtMost).
            double  value = AlertEvaluator.RuleValue(rule, reading);
            double? v     = double.IsNaN(value) ? null : value;
            bool fires    = v is { } x && Compare(x, rule.EffectiveComparator, rule.EffectiveThreshold);

            object? history = null;
            if (range is { } span)
            {
                var b = await ev.BacktestAsync(rule, span, ct);
                history = new
                {
                    range          = req.Range,
                    stepSeconds    = (long)b.Step.TotalSeconds,
                    points         = b.Points.Select(p => new { at = p.At, value = p.Value, groups = p.Groups }),
                    groups         = b.Groups.Select(g => new { id = g.Id, label = g.Label }),
                    firings        = b.Firings,
                    firingSeconds  = (long)b.FiringTime.TotalSeconds,
                    coveredSeconds = (long)b.Covered.TotalSeconds,
                    partial        = b.Partial,
                    partialReason  = b.PartialReason,
                    busy           = b.Busy,
                    error          = b.Error ?? (b.Availability != QueryAvailability.Available
                                         ? $"The {rule.Source.ToString().ToLowerInvariant()} store cannot answer: it is {b.Availability.ToString().ToLowerInvariant()}."
                                         : null),
                    median         = b.Median,
                    p95            = b.P95,
                    peak           = b.Peak,
                };
            }

            // The answer a rule without groups, a measure or a history check has always had —
            // value, threshold, verdict — and what the rest adds only where there is something.
            var answer = new Dictionary<string, object?>
            {
                ["value"]     = v,
                ["threshold"] = rule.EffectiveThreshold,
                ["wouldFire"] = fires,
            };
            // The groups of a rule that reads them: a log or TraceQL rule with keys, a metric rule split by its labels.
            if (rule.GroupBy is { Length: > 0 } && (rule.IsLogAggregation || rule.IsTraceQuery || rule.IsPerGroup))
            {
                // Each group as a check acts on it, as `value` is for the rule: a span read that stopped
                // at its limit has a count's floor where the floor decides, the newest spans' p95 as
                // read, and no value where it cannot decide.
                var acted = reading.Values.Select(g => AlertEvaluator.GroupCheckValue(rule, reading, g.Value)).ToArray();
                answer["groups"] = reading.Values.Take(AlertRule.DefaultMaxGroups).Select((g, i) => new
                {
                    id        = g.Group.Id,
                    key       = g.Group.Parts,
                    label     = g.Group.Label,
                    value     = double.IsFinite(acted[i]) ? acted[i] : (double?)null,
                    wouldFire = double.IsFinite(acted[i]) && Compare(acted[i], rule.EffectiveComparator, rule.EffectiveThreshold),
                }).ToArray();
                answer["groupsFound"] = reading.GroupsFound;
                // Of ALL the groups found, not only the ones listed: "3 of 40 past the threshold".
                answer["groupsPast"]  = acted.Count(v =>
                    double.IsFinite(v) && Compare(v, rule.EffectiveComparator, rule.EffectiveThreshold));
            }
            if (rule.IsLogAggregation)
            {
                answer["scanned"] = reading.Scanned;
                if (AlertLogQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var text, out _, out _, out _))
                    answer["query"] = text;
            }
            // A trace rule's road, as this read took it: its spans — how many were read, and when the
            // read stopped at its limit, the N of "by the newest N spans of the window", how much of
            // the window they cover ("its last 42 s"), and whether a rule on span durations has a
            // threshold no span among them can have run (AlertEvaluator.SampleCannotReach) — or the
            // window's per-service statistics, which a rule they can answer reads first, and how many
            // of the spans they counted may have started outside the window (outsideAtMost). Either
            // says whether part of the window's data went unread (unreadData).
            if (reading.Road is { } road)
            {
                answer["road"] = road switch { AlertReadRoad.Spans => "spans", AlertReadRoad.Traces => "traces", _ => "stats" };
                if (road == AlertReadRoad.Spans) answer["scanned"] = reading.Scanned;
                // A count that is not whole is the least there can be. It is said also where it decides nothing, and `value` is
                // null.
                if (road == AlertReadRoad.Traces && reading.Partial) answer["atLeast"] = reading.Values[0].Value;
                if (reading.SpansRead is { } spansRead) answer["spansRead"] = spansRead;
                if (reading.SampleCovers is { } covers) answer["spansCoverSeconds"] = Math.Round(covers.TotalSeconds, 3);
                if (reading.UnreadData) answer["unreadData"] = true;
                if (reading.OutsideAtMost > 0) answer["outsideAtMost"] = reading.OutsideAtMost;
                if (AlertEvaluator.SampleCannotReach(rule, reading)) answer["spansShorterThanThreshold"] = true;
            }
            if (reading.Partial)
            {
                answer["partial"]       = true;
                answer["partialReason"] = reading.PartialReason;
            }
            if (history is not null) answer["history"] = history;
            return Results.Ok(answer);
        });

        // ── Validate: would this rule be accepted, and what would it read ───────
        // The editor asks while the filter is typed: the same checks a save makes, with the
        // parser's own message and the part of the rule it is about. Nothing is read.
        manage.MapPost("/validate", (AlertRuleUpsertRequest req, AlertRuleStore store) =>
        {
            var existing = string.IsNullOrEmpty(req.Id) ? null : store.GetById(req.Id!);
            if (!TryBuildRule(req.Id, req, existing, validateAll: true, out var rule, out var error, out var field))
                return Results.BadRequest(new { error, field });
            string? query = rule.IsLogAggregation
                && AlertLogQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var text, out _, out _, out _)
                ? text : null;
            // A trace rule's road, as its read takes it: the editor says it before anything is read —
            // its spans, or, for a rule the statistics can answer, the statistics when they vouch for
            // the window, its spans when they do not and one read takes it, and the statistics again
            // when it cannot (a preview then says which it took).
            string? road = AlertEvaluator.TraceRoadOf(rule) switch
            {
                AlertReadRoad.Traces       => "traces",
                AlertReadRoad.Spans        => "spans",
                AlertReadRoad.StatsOrSpans => "statsOrSpans",
                _                          => null,
            };
            return Results.Ok(new { ok = true, query, road });
        });

        // ── Draft: a rule from what the Logs page is showing ────────────────────
        // A search becomes the filter; a `select` becomes the filter, the measures and the
        // group-by — parsed by the Logs page's own parser, so the editor never reads one itself.
        manage.MapPost("/draft", (AlertDraftRequest req) =>
        {
            string text = req.Query?.Trim() ?? "";
            if (text.Length == 0)
                return Results.Ok(new { filter = (string?)null, measures = Array.Empty<object>(), groupBy = Array.Empty<string>() });

            AggregationQuery? q;
            try
            {
                if (!AggregationParser.TryParse(text, out q) || q is null)
                {
                    if (!AlertLogQuery.FilterCompiles(text, out var filterError))
                        return Results.BadRequest(new { error = filterError, field = "query" });
                    return Results.Ok(new { filter = (string?)text, measures = Array.Empty<object>(), groupBy = Array.Empty<string>() });
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Results.BadRequest(new { error = ex.Message, field = "query" });
            }

            return Results.Ok(new
            {
                filter   = q.FilterText,
                measures = q.Aggregates.Select(a => new
                {
                    kind     = (a.Kind, a.Property) switch
                    {
                        (AggregateKind.Count, null) => nameof(AlertMeasureKind.Count),
                        (AggregateKind.Count, _)    => nameof(AlertMeasureKind.CountOf),
                        _                           => a.Kind.ToString(),
                    },
                    property = a.Property is null ? null : AlertLogQuery.RuleText(a.Property),
                    column   = a.Alias,
                }).ToArray(),
                groupBy  = q.Keys.Select(k => AlertLogQuery.RuleText(k.Property)).ToArray(),
            });
        });

        // ── Test: send a one-off notification through the rule's channels ────────
        manage.MapPost("/test", async (AlertRuleUpsertRequest req, AlertRuleStore store, AlertEvaluator ev, CancellationToken ct) =>
        {
            // Resolve masked secrets against the stored rule so the test uses real credentials.
            var existing = string.IsNullOrEmpty(req.Id) ? null : store.GetById(req.Id!);
            if (!TryBuildRule(req.Id, req, existing, out var rule, out var error))
                return Results.BadRequest(new { error });
            if (rule.Channels.Count == 0)
                return Results.BadRequest("No channels configured to test.");
            await ev.SendTestAsync(rule, ct);
            return Results.Ok(new { sent = rule.Channels.Count });
        });

        // ── Acknowledge / un-acknowledge a firing incident (mutes re-notify) ─────
        // `group` names one group of a rule split by groups; without it, every firing group. Naming
        // one takes the right to see it (MayNameGroupsAsync).
        ops.MapPost("/{id}/ack", async (string id, string? group, HttpContext ctx, AlertEvaluator ev, AlertRuleStore store, IAuthorizationService auth) =>
        {
            if (!string.IsNullOrEmpty(group) && !await MayNameGroupsAsync(auth, ctx.User, store.GetById(id))) return GroupsNotYours();
            return ev.Acknowledge(id, ctx.User.Identity?.Name, string.IsNullOrEmpty(group) ? null : group)
                ? Results.Ok() : Results.BadRequest("Rule is not firing.");
        });

        ops.MapDelete("/{id}/ack", async (string id, string? group, HttpContext ctx, AlertEvaluator ev, AlertRuleStore store, IAuthorizationService auth) =>
        {
            if (!string.IsNullOrEmpty(group) && !await MayNameGroupsAsync(auth, ctx.User, store.GetById(id))) return GroupsNotYours();
            return ev.Unacknowledge(id, string.IsNullOrEmpty(group) ? null : group) ? Results.NoContent() : Results.NotFound();
        });

        // ── Forget one group of a rule split by groups (#202) ──────────────────
        // A group gone for good — a retired service under `count < 1` — stops being tracked: its place
        // is free, its acknowledgement goes with it, and a firing one is resolved, "group forgotten by
        // <user>", by the rule's next check. Naming a group takes the right to see it
        // (MayNameGroupsAsync); 404 when the rule does not track it — forgotten already, or gone.
        ops.MapDelete("/{id}/groups/{group}", async (string id, string group, HttpContext ctx, AlertEvaluator ev, AlertRuleStore store, IAuthorizationService auth) =>
        {
            if (!await MayNameGroupsAsync(auth, ctx.User, store.GetById(id))) return GroupsNotYours();
            return ev.ForgetGroup(id, group, ctx.User.Identity?.Name) == AlertForgetResult.Forgotten
                ? Results.NoContent() : Results.NotFound();
        });

        // ── CRUD ────────────────────────────────────────────────────────────────
        // Secrets are redacted in every response; on upsert a redacted (unchanged) secret
        // is merged back from the stored rule so it is never lost or exposed to the client.
        group.MapGet("/", (AlertRuleStore store) => Results.Ok(store.GetAll().Select(Redact)));

        group.MapGet("/{id}", (string id, AlertRuleStore store) =>
            store.GetById(id) is { } r ? Results.Ok(Redact(r)) : Results.NotFound());

        manage.MapPost("/", (HttpContext ctx, AlertRuleUpsertRequest req, AlertRuleStore store) =>
        {
            if (!TryBuildRule(null, req, null, validateAll: false, out var rule, out var error, out var field))
                return Results.BadRequest(new { error, field });
            store.Upsert(rule);
            return Results.Created(ctx.AppUrl($"/api/alerts/{rule.Id}"), Redact(rule));
        });

        manage.MapPut("/{id}", (string id, AlertRuleUpsertRequest req, AlertRuleStore store) =>
        {
            var existing = store.GetById(id);
            if (existing is null) return Results.NotFound();
            if (!TryBuildRule(id, req, existing, validateAll: false, out var rule, out var error, out var field))
                return Results.BadRequest(new { error, field });
            store.Upsert(rule);
            return Results.Ok(Redact(rule));
        });

        manage.MapDelete("/{id}", (string id, AlertRuleStore store) =>
            store.Delete(id) ? Results.NoContent() : Results.NotFound());
    }

    // ── Mapping ─────────────────────────────────────────────────────────────────

    /// <summary>Sentinel returned to the client in place of a set secret; sent back verbatim = "unchanged".
    /// ASCII so it round-trips through any client body encoding.</summary>
    private const string SecretMask = "********";

    /// <summary>
    /// Maps an upsert payload onto an <see cref="AlertRule"/>, resolving masked secrets against
    /// <paramref name="existing"/>. Returns false with <paramref name="error"/> set when the
    /// payload tries to keep a stored secret while redirecting the channel — see
    /// <see cref="RedirectsAMaskedSecret"/>.
    /// </summary>
    private static bool TryBuildRule(
        string? id, AlertRuleUpsertRequest req, AlertRule? existing,
        out AlertRule rule, out string? error)
        => TryBuildRule(id, req, existing, validateAll: false, out rule, out error, out _);

    /// <param name="validateAll">Check the filter, measure and keys whether or not they changed —
    /// the editor's validate call and the preview, which act on the rule as sent, not as stored.</param>
    /// <param name="field">The part of the rule an <paramref name="error"/> is about: <c>filter</c>,
    /// <c>traceSearch</c>, <c>measure</c>, <c>groupBy</c> or <c>channels</c>.</param>
    private static bool TryBuildRule(
        string? id, AlertRuleUpsertRequest req, AlertRule? existing, bool validateAll,
        out AlertRule rule, out string? error, out string? field)
    {
        field = null;
        req.Filter = FilterMeant(req, existing);

        var source = ParseEnum(req.Source, AlertSource.Log);
        bool filterChanged = validateAll || existing is null || existing.Source != source
            || !string.Equals(req.Filter ?? "", existing.Filter ?? "", StringComparison.Ordinal);

        AlertMeasure? measure = null;
        if (req.Measure is { } m)
        {
            if (!Enum.TryParse<AlertMeasureKind>(m.Kind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind)
                || int.TryParse(m.Kind, out _))
            {
                rule  = null!;
                error = source == AlertSource.Trace
                    ? $"Unknown measure '{m.Kind}' — it is one of count, errorRate, p50, p95, p99, max and avg."
                    : $"Unknown measure '{m.Kind}' — it is one of count, countOf, sum, min, max and avg.";
                field = "measure";
                return false;
            }
            measure = new AlertMeasure { Kind = kind, Property = string.IsNullOrWhiteSpace(m.Property) ? null : m.Property.Trim() };
        }

        if (!TryReadTraceSearch(req, source, existing, measure, validateAll, out var search, out error, out field))
        {
            rule = null!;
            return false;
        }

        // A stored rule must stay editable even if a later parser refuses it — the first thing anyone
        // will want to do with it is turn it off. So a filter, measure and keys are held to the parser
        // only when they changed (or for the editor's validate call and the preview, which act on the
        // rule as sent).
        bool definitionChanged = filterChanged || existing is null || !SameMeasure(existing.Measure, measure)
            || !SameKeys(existing.GroupBy, req.GroupBy) || existing.PerGroup != req.PerGroup;

        bool ok = source switch
        {
            AlertSource.Trace when search is not null => true,
            AlertSource.Trace  => TraceDefinitionHolds(req, measure, definitionChanged, out error, out field),
            AlertSource.Metric => MetricDefinitionHolds(req, existing, measure, validateAll, out error, out field),
            _                  => LogDefinitionHolds(req, existing, measure, validateAll, filterChanged, out error, out field),
        };
        if (!ok)
        {
            rule = null!;
            return false;
        }

        var prev = existing?.Channels ?? [];
        var dtos = req.Channels ?? [];
        var channels = new List<AlertChannel>(dtos.Count);
        for (int i = 0; i < dtos.Count; i++)
        {
            // The stored channel a masked (unchanged) secret is kept from: the one the client names by
            // its ref — so removing a channel before it does not hand it the removed one's secrets —
            // or, from a client that sends no ref, the one at the same position, as before.
            var prevCh = dtos[i].Ref is int r
                ? (r >= 0 && r < prev.Count ? prev[r] : null)
                : (i < prev.Count ? prev[i] : null);
            if (RedirectsAMaskedSecret(dtos[i], prevCh))
            {
                rule  = null!;
                error = $"Channel #{i + 1}: the destination changed while a secret was left masked. " +
                        "Re-enter the secret to point this channel somewhere new.";
                field = "channels";
                return false;
            }
            // A mask with nothing stored to keep it from would be saved as the value itself — a header
            // renamed, a channel whose stored one is gone — and sent as "********". Refused instead.
            if (MaskWithoutStoredValue(dtos[i], prevCh))
            {
                rule  = null!;
                error = $"Channel #{i + 1}: a hidden value has nothing stored to keep it from — it was renamed, " +
                        "or the channel it belonged to is gone. Enter the value again.";
                field = "channels";
                return false;
            }
            var ch = MapChannel(dtos[i], prevCh);
            if (ch is not null) channels.Add(ch);
        }

        error = null;
        bool deadMans = req.NoData && source == AlertSource.Log;
        rule  = new AlertRule
        {
            Id          = id ?? (string.IsNullOrEmpty(req.Id) ? Guid.NewGuid().ToString("N")[..8] : req.Id!),
            Name        = string.IsNullOrWhiteSpace(req.Name) ? "Unnamed" : req.Name!,
            Enabled     = req.Enabled,
            Severity    = ParseEnum(req.Severity, AlertSeverity.Warning),
            Source      = ParseEnum(req.Source, AlertSource.Log),
            // A dead-man's switch is stored as what it means, count < 1: a build that predates the
            // switch read its comparator and threshold, not the flag — rolled back to, it reads it right.
            Comparator  = deadMans ? AlertComparator.LessThan : ParseEnum(req.Comparator, AlertComparator.GreaterOrEqual),
            Threshold   = deadMans ? 1 : req.Threshold,
            Window      = TimeSpan.FromSeconds(req.WindowSeconds   > 0 ? req.WindowSeconds   : 300),
            For         = TimeSpan.FromSeconds(req.ForSeconds      > 0 ? req.ForSeconds      : 0),
            Cooldown       = TimeSpan.FromSeconds(req.CooldownSeconds > 0 ? req.CooldownSeconds : 900),
            RepeatInterval = TimeSpan.FromSeconds(req.RepeatSeconds > 0 ? req.RepeatSeconds : 0),
            EscalateAfter  = TimeSpan.FromSeconds(req.EscalateSeconds > 0 ? req.EscalateSeconds : 0),
            Filter      = search is null ? req.Filter : search.NearQuery(),
            TraceSearch = search,
            FilterBeforeEscapes = existing?.FilterBeforeEscapes is { } before && before != req.Filter ? before : null,
            NoData      = req.NoData,
            Measure     = search is null ? measure : new AlertMeasure { Kind = AlertMeasureKind.Count },
            PerGroup    = req.PerGroup,
            MaxGroups   = Math.Clamp(req.MaxGroups ?? AlertRule.DefaultMaxGroups, 1, AlertRule.MaxGroupsLimit),
            // Stored as the evaluator reads them: a metric's name without the spaces around it, an
            // aggregation in lower case — the editor's choices are lower case, and a rule saved through
            // the API as "Quantile" would otherwise come back to it as no choice at all.
            Metric      = req.Metric?.Trim(),
            Aggregation = req.Aggregation?.Trim().ToLowerInvariant(),
            Quantile    = req.Quantile,
            GroupBy     = req.GroupBy,
            Labels      = req.Labels,
            Service     = req.Service,
            TraceMetric = ParseEnum(req.TraceMetric, TraceMetricKind.ErrorRatePct),
            Channels    = channels,
            Template    = req.Template,
        };
        return true;
    }

    /// <summary>
    /// The filter the caller means. One that read the rule before TraceQL's strings had escapes (#214) — a page
    /// left open over the upgrade, a script that puts the whole rule — sends the text it read, to turn the rule
    /// off as well: read by the rules of now, <c>"\d+"</c> would be refused, and <c>"C:\new"</c> saved as another
    /// filter, with nothing said. So that text is taken for the words the store reads it as, whatever the rule's
    /// filter is by now. A caller that knows the escapes says so
    /// (<see cref="AlertRuleUpsertRequest.StringEscapes"/>), and the same text is what it says: <c>"\\d+"</c>,
    /// typed over a rule that had it and asked for a backslash, is digits.
    /// </summary>
    private static string? FilterMeant(AlertRuleUpsertRequest req, AlertRule? existing) =>
        !req.StringEscapes && existing?.FilterBeforeEscapes is { } before && req.Filter == before
        && ParseEnum(req.Source, AlertSource.Log) == AlertSource.Trace
            ? TraceQLString.FromBeforeEscapes(before)
            : req.Filter;

    private static readonly JsonSerializerOptions TraceSearchJson =
        new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>
    /// The search of a rule that counts traces; null for a rule that does not. It is read by the rules of the Traces page, and
    /// refused in their words.
    ///
    /// <para>A CALLER THAT SAYS NOTHING OF IT KEEPS THE ONE THAT IS STORED, when what it sends of the filter, the measure and
    /// the keys is what is stored too: a page left open over the upgrade, or a script from before it, puts the whole rule as it
    /// knows it, to turn it off as well. To say that there is none is to send <c>null</c>.</para>
    /// </summary>
    private static bool TryReadTraceSearch(
        AlertRuleUpsertRequest req, AlertSource source, AlertRule? existing, AlertMeasure? measure, bool validateAll,
        out AlertTraceSearch? search, out string? error, out string? field)
    {
        search = null; error = null; field = null;
        var stored = existing is { IsTraceCount: true } ? existing : null;
        if (req.TraceSearch.ValueKind == JsonValueKind.Null) return true;
        if (req.TraceSearch.ValueKind == JsonValueKind.Undefined)
        {
            // No filter and an empty one are the same: what is stored for a rule that counts every trace is the empty one.
            if (source == AlertSource.Trace && stored is not null && (req.Filter ?? "") == (stored.Filter ?? "")
                && SameMeasure(stored.Measure, measure) && req.GroupBy is not { Length: > 0 } && !req.PerGroup)
                search = stored.TraceSearch;
            return true;
        }

        if (source != AlertSource.Trace) return Refuse("Only a rule on traces has a traceSearch.", "traceSearch", out error, out field);
        AlertTraceSearch? asked;
        try { asked = req.TraceSearch.Deserialize<AlertTraceSearch>(TraceSearchJson); }
        catch (JsonException) { asked = null; }
        if (asked is null)
            return Refuse("A traceSearch has the fields of the Traces page and no other: service, name, status, minDurationMs, maxDurationMs "
                        + "and httpStatus, the durations in numbers and the rest in text.", "traceSearch", out error, out field);

        if (!validateAll && asked == stored?.TraceSearch)        search = asked;
        else if (asked.TryRead(out _, out string? refusal))      search = asked.Tidied();
        else return Refuse(refusal, "traceSearch", out error, out field);

        if (measure is { IsCount: false })
            return Refuse("A rule with a traceSearch counts traces: it has no other measure.", "measure", out error, out field);
        if (req.GroupBy is { Length: > 0 } || req.PerGroup)
            return Refuse("A rule that counts traces is not split by groups.", "groupBy", out error, out field);
        if (!string.IsNullOrWhiteSpace(req.Filter) && req.Filter != search.NearQuery() && req.Filter != stored?.Filter)
            return Refuse("A rule on traces has a filter or a traceSearch, not both.", "filter", out error, out field);
        return true;
    }

    /// <summary>No measure and a count are not the same: with a group-by, only the count makes groups (<see cref="AlertRule.IsPlainLogCount"/>).</summary>
    private static bool SameMeasure(AlertMeasure? a, AlertMeasure? b) =>
        (a is null) == (b is null)
        && (a is null || (a.Kind == b!.Kind && string.Equals(a.Property ?? "", b.Property ?? "", StringComparison.Ordinal)));

    private static bool SameKeys(string[]? a, string[]? b) => (a ?? []).SequenceEqual(b ?? [], StringComparer.Ordinal);

    private static bool SameLabels(Dictionary<string, string>? a, Dictionary<string, string>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0)
        && (a is null || a.All(kv => b!.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal)));

    /// <summary>
    /// A log rule: its filter compiles, and with a measure or groups its <c>select</c> parses
    /// (<see cref="AlertLogQuery.TryBuild"/>) — the Logs page's parser, held to the letter.
    /// </summary>
    private static bool LogDefinitionHolds(
        AlertRuleUpsertRequest req, AlertRule? existing, AlertMeasure? measure, bool validateAll, bool filterChanged,
        out string? error, out string? field)
    {
        // A rule is only as good as the query it counts. An unparseable filter was accepted,
        // stored, and then failed on every tick from then on — the evaluator logs a warning
        // per rule and carries on, so a rule that can NEVER fire is indistinguishable from
        // one that simply has not fired yet. Refuse it while someone is looking at it.
        //
        // Only when the filter CHANGED, though: a rule saved before this check exists and no
        // longer compiles must still be editable, and the first thing anyone will want to do
        // with it is turn it off. Refusing the whole upsert would leave it stuck on, firing
        // nothing, with no way to reach it but the database.
        if (filterChanged && AggregationParser.LooksLikeAggregation(req.Filter))
        {
            // An aggregation is a table, and a rule compares one value with a threshold. The
            // evaluator would read this as free text, match nothing, and give back a rule that
            // can never fire — which looks exactly like one that has not fired yet. Its parts
            // have places of their own: the where-clause here, the column in the measure, the
            // keys in the group-by (the draft endpoint takes a select apart into them).
            return Refuse("A rule's filter is the where-part of a query, so it cannot be an aggregation. " +
                          "Put the filter here and choose the measure and the group-by beside it.", "filter", out error, out field);
        }
        if (filterChanged && !string.IsNullOrWhiteSpace(req.Filter))
        {
            try { CompiledFilter.Compile(req.Filter); }
            catch (Exception ex) { return Refuse($"Invalid filter: {ex.Message}", "filter", out error, out field); }
        }

        // The measure and the groups. A log rule with either is read as the Logs page's select,
        // so it is held to the page's parser — the select it builds must parse, and parse back to
        // this filter, measure and keys (AlertLogQuery.TryBuild).
        var probe = new AlertRule
        {
            Id = "probe", Name = "probe", Source = AlertSource.Log, Filter = req.Filter, Measure = measure, GroupBy = req.GroupBy,
            PerGroup = req.PerGroup,
        };
        // A rule that starts to be read as a select — a measure or a split added to keys it
        // already had — is new to the parser even when its filter, measure and keys are not.
        bool definitionChanged = validateAll || existing is null || filterChanged || existing.Source != AlertSource.Log
            || !SameMeasure(existing.Measure, measure) || !SameKeys(existing.GroupBy, req.GroupBy)
            || existing.IsLogAggregation != probe.IsLogAggregation;
        if (probe.IsLogAggregation && definitionChanged
            && !AlertLogQuery.TryBuild(req.Filter, measure, req.GroupBy, out _, out _, out error, out field))
            return false;
        if (req.NoData && measure is { IsCount: false })
            return Refuse("The dead-man's switch fires when no event arrives, so its value is a count. "
                        + "Choose a count, or turn the switch off.", "measure", out error, out field);

        error = null; field = null;
        return true;
    }

    /// <summary>
    /// A trace rule. With a measure it is a TraceQL rule: its filter parsed by the Traces page's
    /// parser, its keys by the engine's, its measure one of a trace rule's (<see cref="AlertTraceQuery.TryBuild"/>).
    /// Without one it is the rule every trace rule was before — a service and a statistic — and a
    /// filter, keys or a split, which it would not read, are refused rather than stored to be ignored.
    /// </summary>
    private static bool TraceDefinitionHolds(
        AlertRuleUpsertRequest req, AlertMeasure? measure, bool definitionChanged, out string? error, out string? field)
    {
        if (!definitionChanged) { error = null; field = null; return true; }
        if (measure is null)
        {
            if (!string.IsNullOrWhiteSpace(req.Filter) || req.GroupBy is { Length: > 0 } || req.PerGroup)
                return Refuse("A trace rule with a filter, keys or a split by groups has a measure: "
                            + "count, errorRate, p50, p95, p99, max or avg.", "measure", out error, out field);
            error = null; field = null;
            return true;
        }
        return AlertTraceQuery.TryBuild(req.Filter, measure, req.GroupBy, out _, out error, out field);
    }

    /// <summary>
    /// A metric rule: an aggregation the metric engine has, a quantile in (0, 1] for a quantile,
    /// and every label and key named. The label filter's values are the engine's to compare
    /// (<c>MetricReader.LabelValueMatches</c>), as on the Metrics page; nothing here reads them.
    /// A measure is a log or trace rule's: a metric rule's is its aggregation.
    /// </summary>
    private static bool MetricDefinitionHolds(
        AlertRuleUpsertRequest req, AlertRule? existing, AlertMeasure? measure, bool validateAll,
        out string? error, out string? field)
    {
        bool changed = validateAll || existing is null || existing.Source != AlertSource.Metric
            || measure is not null
            // Trimmed on both sides: the save trims the name it stores, but a rule saved before it did
            // keeps its spaces, and a toggle of such a rule changes nothing of its definition. In any
            // case, as the engine finds a metric and as a rule's groups know their definition
            // (AlertEvaluator.GroupDefinition): a name written in another case is the same metric.
            || !string.Equals(req.Metric?.Trim() ?? "", existing.Metric?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(req.Aggregation ?? "", existing.Aggregation ?? "", StringComparison.OrdinalIgnoreCase)
            || req.Quantile != existing.Quantile || req.PerGroup != existing.PerGroup
            || !SameKeys(existing.GroupBy, req.GroupBy) || !SameLabels(existing.Labels, req.Labels);
        if (!changed) { error = null; field = null; return true; }

        if (measure is not null)
            return Refuse("A metric rule measures by its aggregation — rate, avg, max and the rest — not by a measure.",
                "measure", out error, out field);
        // A rule saved with no metric before this was checked keeps being toggled: only a new or
        // changed definition is held to it.
        if (string.IsNullOrWhiteSpace(req.Metric))
            return Refuse("A metric rule names the metric it reads.", "metric", out error, out field);
        var agg = Ameto.Metrics.MetricAggregation.Last;
        if (!string.IsNullOrWhiteSpace(req.Aggregation)
            && (!Enum.TryParse(req.Aggregation, ignoreCase: true, out agg) || !Enum.IsDefined(agg) || int.TryParse(req.Aggregation, out _)))
            return Refuse($"Unknown aggregation '{req.Aggregation}' — it is one of "
                        + string.Join(", ", Enum.GetNames<Ameto.Metrics.MetricAggregation>().Select(n => n.ToLowerInvariant())) + ".",
                "aggregation", out error, out field);
        if (agg == Ameto.Metrics.MetricAggregation.Quantile && req.Quantile is not (> 0 and <= 1))
            return Refuse("A quantile is a number above 0 and up to 1 — 0.95 for p95.", "quantile", out error, out field);
        if (req.Labels is { } labels && labels.Keys.Any(string.IsNullOrWhiteSpace))
            return Refuse("Each label of the filter is named.", "labels", out error, out field);
        if (req.GroupBy is { } keys && keys.Any(string.IsNullOrWhiteSpace))
            return Refuse("Each label to group by is named.", "groupBy", out error, out field);

        error = null; field = null;
        return true;
    }

    private static bool Refuse(string message, string part, out string? error, out string? field)
    {
        error = message; field = part;
        return false;
    }

    // ── Preview helpers ─────────────────────────────────────────────────────────

    private static IResult StoreCannotAnswer(HttpContext ctx, AlertRule rule, QueryAvailability availability)
    {
        // Retry-After only for Loading, which ends by itself. Closed ends with a restart, and so does
        // a metric store's Degraded — and a log store's, unless all it waits for is an interrupted
        // merge's output, which its maintenance decides once it can read it (commits it whole, or sets
        // it aside torn) or finds it gone; a trace store's ends once its background retries have read or
        // settled what its load could not (#183), a directory it could not list included, tried 10 s to
        // 10 min apart; a window of a file it settled is read in part from then on. No time can be
        // promised, so none is.
        if (availability == QueryAvailability.Loading)
            ctx.Response.Headers.RetryAfter = "5";
        string source = rule.Source.ToString().ToLowerInvariant();
        return Results.Json(
            new { error = availability switch
            {
                QueryAvailability.Loading =>
                    $"The {source} store is still loading its data, so the rule cannot be previewed yet. Try again in a moment.",
                QueryAvailability.Degraded when rule.Source == AlertSource.Trace =>
                    "The trace store could not load all of its data at startup, so the rule's value would be partial "
                  + "and rules over it are not evaluated. What it could not read it tries again in the background, and "
                  + "its rules are evaluated again once nothing is left to try, with no restart — a window that held a "
                  + "file it settled as damaged or gone is read in part from then on, and said so (see "
                  + "Ameto:Alerts:EvaluateOnDegradedStore).",
                QueryAvailability.Degraded when rule.Source == AlertSource.Log =>
                    "The log store could not load all of its data at startup, so the rule's value would be partial: "
                  + "rules over it are not evaluated until the server restarts — unless all it waits for is the output "
                  + "of an interrupted merge it could not read, which it decides once it can — commits it whole, or sets "
                  + "it aside torn — or finds it gone (see Ameto:Alerts:EvaluateOnDegradedStore).",
                QueryAvailability.Degraded =>
                    $"The {source} store could not load all of its data at startup, so the rule's value would be partial: "
                  + "rules over it are not evaluated until the server restarts (see Ameto:Alerts:EvaluateOnDegradedStore).",
                _ => $"The {source} store is shut down, so the rule cannot be previewed.",
            } },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Every search slot is taken: the answer the search endpoints give (EndpointMapper.Refused).</summary>
    private static IResult Busy(HttpContext ctx)
    {
        ctx.Response.Headers.RetryAfter = "5";
        return Results.Json(
            new { error = "Too many searches are running. Try again in a moment." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static bool TryParseRange(string range, out TimeSpan span)
    {
        span = range switch
        {
            "1h"  => TimeSpan.FromHours(1),
            "6h"  => TimeSpan.FromHours(6),
            "24h" => TimeSpan.FromHours(24),
            "7d"  => TimeSpan.FromDays(7),
            _     => TimeSpan.Zero,
        };
        return span > TimeSpan.Zero;
    }

    // ── Who sees a group's key ──────────────────────────────────────────────────

    /// <summary>The sources whose data the caller may view — the policies the pages themselves require.</summary>
    private static async Task<HashSet<AlertSource>> ViewableSourcesAsync(IAuthorizationService auth, ClaimsPrincipal user)
    {
        var view = new HashSet<AlertSource>();
        if ((await auth.AuthorizeAsync(user, null, AuthServiceExtensions.PolicyViewLogs)).Succeeded)    view.Add(AlertSource.Log);
        if ((await auth.AuthorizeAsync(user, null, AuthServiceExtensions.PolicyViewMetrics)).Succeeded) view.Add(AlertSource.Metric);
        if ((await auth.AuthorizeAsync(user, null, AuthServiceExtensions.PolicyViewTraces)).Succeeded)  view.Add(AlertSource.Trace);
        return view;
    }

    /// <summary>A rule that is gone has no source to show a key under: its keys stay hidden.</summary>
    private static bool MayView(AlertRule? rule, HashSet<AlertSource> view) => rule is not null && view.Contains(rule.Source);

    /// <summary>
    /// Whether the caller may act on one group of <paramref name="rule"/> by its id — the right to
    /// see the group, no less. A group's id is an unsalted hash of its key, so an answer that
    /// differs between a tracked id and an untracked one would let a caller who may not see the
    /// keys test guessed ones; such a caller gets the same refusal for every id. A rule that does
    /// not exist has no groups to hide (and every reader sees which rules exist): the request goes
    /// on to say so as before.
    /// </summary>
    private static async Task<bool> MayNameGroupsAsync(IAuthorizationService auth, ClaimsPrincipal user, AlertRule? rule) =>
        rule is null || MayView(rule, await ViewableSourcesAsync(auth, user));

    private static IResult GroupsNotYours() => Results.Json(
        new { error = "Naming one group of a rule takes the permission to view the rule's source." },
        statusCode: StatusCodes.Status403Forbidden);

    /// <summary>A rule's state as the caller may see it: without its groups and the words of its filter's fault when they may not view its source.</summary>
    private static AlertStateSnapshot StateFor(AlertStateSnapshot s, AlertRule? rule, HashSet<AlertSource> view)
    {
        if ((s.Groups is null && s.Skipped?.Error is null) || MayView(rule, view)) return s;
        return new AlertStateSnapshot
        {
            RuleId = s.RuleId, State = s.State, LastValue = s.LastValue, PendingSince = s.PendingSince,
            LastFiredAt = s.LastFiredAt, EvaluatedAt = s.EvaluatedAt, AckedAt = s.AckedAt, AckedBy = s.AckedBy,
            Groups = null, GroupsOverLimit = s.GroupsOverLimit, GroupsNotTracked = s.GroupsNotTracked,
            GroupsTotal = s.GroupsTotal, GroupsFiring = s.GroupsFiring, GroupsPending = s.GroupsPending,
            Error = s.Error, Skipped = s.Skipped is null ? null : s.Skipped with { Error = null },
        };
    }

    // An entry about one group stays an entry about A group — an empty id, not a missing one, which
    // would read as the whole rule — and keeps no trace of which: not the label, and not the id,
    // which is a hash of the key that a guessed key could be checked against.
    private const string HiddenGroup = "(a group)";

    // The note stays: it names no group — "group forgotten by X" names a user, as an acknowledgement does.
    private static AlertHistoryEntry WithoutGroup(AlertHistoryEntry h) => new()
    {
        RuleId = h.RuleId, RuleName = h.RuleName, Severity = h.Severity, State = h.State,
        Value = h.Value, Threshold = h.Threshold, At = h.At,
        GroupId = "", Group = HiddenGroup, Note = h.Note,
    };

    private static AlertSilence WithoutGroup(AlertSilence s) => new()
    {
        Id = s.Id, RuleId = s.RuleId, Reason = s.Reason, Until = s.Until, CreatedAt = s.CreatedAt,
        GroupId = "", Group = HiddenGroup,
    };

    /// <summary>
    /// True when the payload asks to keep a stored secret — a field left at
    /// <see cref="SecretMask"/> — while aiming the channel at a different destination than the
    /// one that secret was stored against.
    /// <para>
    /// Redaction means a caller can read a rule back with every secret masked. Without this
    /// check they could then change only the URL, host or chat id, send the mask straight back,
    /// and have the server resolve the stored credential and hand it to a destination of their
    /// choosing — an SMTP password offered to an attacker's mail server, a webhook's
    /// <c>Authorization</c> header POSTed to an attacker's endpoint, a <c>{{secret.*}}</c>
    /// interpolated into an attacker's HTTP-flow step. Requiring the secret to be re-entered
    /// whenever the destination moves keeps a redirected channel from inheriting it.
    /// </para>
    /// <para>
    /// Channels whose destination <em>is</em> the secret (slack / discord / teams / pagerduty)
    /// cannot be redirected this way: changing the destination means supplying the secret. Nor
    /// does a type change or a brand-new channel need checking — neither resolves a stored value.
    /// </para>
    /// </summary>
    private static bool RedirectsAMaskedSecret(ChannelDto d, AlertChannel? prev)
    {
        if (prev is null) return false; // nothing stored at this slot to resolve a mask against

        return d.Type?.ToLowerInvariant() switch
        {
            "webhook" => HasMasked(d.Headers) && prev is WebhookChannel w
                      && !string.Equals(d.Url, w.Url, StringComparison.Ordinal),

            // The credential travels to Host:Port via SMTP AUTH, so both pin the secret.
            "smtp" => d.Password == SecretMask && prev is SmtpChannel s
                   && (!string.Equals(d.Host, s.Host, StringComparison.OrdinalIgnoreCase)
                       || (d.Port ?? 587) != s.Port),

            // The bot token is spent by messaging ChatId — a new chat is a new destination.
            "telegram" => d.BotToken == SecretMask && prev is TelegramChannel t
                       && !string.Equals(d.ChatId, t.ChatId, StringComparison.Ordinal),

            // Any step edit can move a {{secret.*}} somewhere new — URL, header or body —
            // so the whole step list must be untouched for masked secrets to resolve.
            "httpflow" => HasMasked(d.Secrets) && prev is HttpFlowChannel h
                       && !SameSteps(d.Steps, h.Steps),

            _ => false,
        };
    }

    private static bool HasMasked(Dictionary<string, string>? values) =>
        values is not null && values.Values.Any(static v => v == SecretMask);

    /// <summary>
    /// A field left at <see cref="SecretMask"/> with no stored value to stand for: a webhook header
    /// or an HTTP-flow secret under a name the stored channel does not have, or any other masked
    /// secret whose stored channel is not of its kind or holds none. Saved, the mask would become
    /// the value — a webhook sending <c>Authorization: ********</c> — or the channel would drop out.
    /// </summary>
    private static bool MaskWithoutStoredValue(ChannelDto d, AlertChannel? prev) => d.Type?.ToLowerInvariant() switch
    {
        "webhook"   => d.Headers is { } h && h.Any(kv => kv.Value == SecretMask
                         && !((prev as WebhookChannel)?.Headers?.ContainsKey(kv.Key) ?? false)),
        "httpflow"  => d.Secrets is { } s && s.Any(kv => kv.Value == SecretMask
                         && !((prev as HttpFlowChannel)?.Secrets?.ContainsKey(kv.Key) ?? false)),
        "smtp"      => d.Password   == SecretMask && string.IsNullOrEmpty((prev as SmtpChannel)?.Password),
        "telegram"  => d.BotToken   == SecretMask && string.IsNullOrEmpty((prev as TelegramChannel)?.BotToken),
        "slack"     => d.WebhookUrl == SecretMask && string.IsNullOrEmpty((prev as SlackChannel)?.WebhookUrl),
        "discord"   => d.WebhookUrl == SecretMask && string.IsNullOrEmpty((prev as DiscordChannel)?.WebhookUrl),
        "teams"     => d.WebhookUrl == SecretMask && string.IsNullOrEmpty((prev as TeamsChannel)?.WebhookUrl),
        "pagerduty" => d.RoutingKey == SecretMask && string.IsNullOrEmpty((prev as PagerDutyChannel)?.RoutingKey),
        _           => false,
    };

    /// <summary>Structural equality over the step list — any field change counts as a move.</summary>
    private static bool SameSteps(List<HttpFlowStep>? incoming, List<HttpFlowStep> stored) =>
        JsonSerializer.Serialize(incoming ?? []) == JsonSerializer.Serialize(stored);

    private static AlertChannel? MapChannel(ChannelDto d, AlertChannel? prev)
    {
        var ch = BuildChannel(d, prev);
        if (ch is not null)
        {
            ch.EscalationOnly = d.EscalationOnly;
            ch.MinSeverity    = Enum.TryParse<AlertSeverity>(d.MinSeverity, true, out var s) ? s : null;
        }
        return ch;
    }

    private static AlertChannel? BuildChannel(ChannelDto d, AlertChannel? prev)
    {
        switch (d.Type?.ToLowerInvariant())
        {
            case "webhook":
                if (string.IsNullOrEmpty(d.Url)) return null;
                return new WebhookChannel { Url = d.Url!, Headers = UnmaskHeaders(d.Headers, (prev as WebhookChannel)?.Headers) };

            case "smtp":
                if (string.IsNullOrEmpty(d.Host) || string.IsNullOrEmpty(d.From) || string.IsNullOrEmpty(d.To)) return null;
                return new SmtpChannel
                {
                    Host = d.Host!, Port = d.Port ?? 587, UseSsl = d.UseSsl ?? true, Username = d.Username,
                    Password = Unmask(d.Password, (prev as SmtpChannel)?.Password), From = d.From!, To = d.To!,
                };

            case "telegram":
                var token = Unmask(d.BotToken, (prev as TelegramChannel)?.BotToken);
                if (string.IsNullOrEmpty(d.ChatId) || string.IsNullOrEmpty(token)) return null;
                return new TelegramChannel { BotToken = token!, ChatId = d.ChatId! };

            case "slack":
                var slackUrl = Unmask(d.WebhookUrl, (prev as SlackChannel)?.WebhookUrl);
                return string.IsNullOrEmpty(slackUrl) ? null : new SlackChannel { WebhookUrl = slackUrl! };

            case "discord":
                var discordUrl = Unmask(d.WebhookUrl, (prev as DiscordChannel)?.WebhookUrl);
                return string.IsNullOrEmpty(discordUrl) ? null : new DiscordChannel { WebhookUrl = discordUrl! };

            case "teams":
                var teamsUrl = Unmask(d.WebhookUrl, (prev as TeamsChannel)?.WebhookUrl);
                return string.IsNullOrEmpty(teamsUrl) ? null : new TeamsChannel { WebhookUrl = teamsUrl! };

            case "pagerduty":
                var key = Unmask(d.RoutingKey, (prev as PagerDutyChannel)?.RoutingKey);
                return string.IsNullOrEmpty(key) ? null : new PagerDutyChannel { RoutingKey = key! };

            case "httpflow":
                var steps = d.Steps ?? [];
                if (steps.Count == 0) return null;
                return new HttpFlowChannel
                {
                    Steps   = steps,
                    Secrets = MergeSecrets(d.Secrets, (prev as HttpFlowChannel)?.Secrets),
                };

            default: return null;
        }
    }

    /// <summary>Write-only merge for the secret variables: an unchanged (masked) value keeps the stored one.</summary>
    private static Dictionary<string, string> MergeSecrets(Dictionary<string, string>? incoming, Dictionary<string, string>? existing)
    {
        var result = new Dictionary<string, string>();
        if (incoming is null) return result;
        foreach (var (k, v) in incoming)
            result[k] = v == SecretMask && existing is not null && existing.TryGetValue(k, out var e) ? e : v;
        return result;
    }

    // ── Secret redaction (responses) + unmask-merge (requests) ────────────────────

    private static AlertRule Redact(AlertRule r) => new()
    {
        Id          = r.Id, Name = r.Name, Enabled = r.Enabled, Severity = r.Severity, Source = r.Source,
        Comparator  = r.Comparator, Threshold = r.Threshold, Window = r.Window, For = r.For, Cooldown = r.Cooldown,
        RepeatInterval = r.RepeatInterval, EscalateAfter = r.EscalateAfter,
        Filter      = r.Filter, NoData = r.NoData, Metric = r.Metric, Aggregation = r.Aggregation, Quantile = r.Quantile,
        Measure     = r.Measure, PerGroup = r.PerGroup, MaxGroups = r.MaxGroups, TraceSearch = r.TraceSearch,
        GroupBy     = r.GroupBy, Labels = r.Labels, Service = r.Service, TraceMetric = r.TraceMetric,
        Channels    = r.Channels.Select(RedactChannel).ToList(), Template = r.Template,
    };

    /// <param name="index">The channel's place in the stored rule — its <see cref="AlertChannel.Ref"/>.</param>
    private static AlertChannel RedactChannel(AlertChannel ch, int index)
    {
        AlertChannel red = ch switch
        {
            TelegramChannel t => new TelegramChannel { ChatId = t.ChatId, BotToken = Mask(t.BotToken) },
            SmtpChannel s     => new SmtpChannel { Host = s.Host, Port = s.Port, UseSsl = s.UseSsl, Username = s.Username,
                                                   Password = Mask(s.Password), From = s.From, To = s.To },
            WebhookChannel w  => new WebhookChannel { Url = w.Url, Headers = w.Headers?.ToDictionary(kv => kv.Key, _ => SecretMask) },
            SlackChannel s     => new SlackChannel     { WebhookUrl = Mask(s.WebhookUrl) },
            DiscordChannel d   => new DiscordChannel   { WebhookUrl = Mask(d.WebhookUrl) },
            TeamsChannel tm    => new TeamsChannel     { WebhookUrl = Mask(tm.WebhookUrl) },
            PagerDutyChannel p => new PagerDutyChannel { RoutingKey = Mask(p.RoutingKey) },
            HttpFlowChannel hf => new HttpFlowChannel  { Steps = hf.Steps, Secrets = hf.Secrets.ToDictionary(kv => kv.Key, _ => SecretMask) },
            _ => ch,
        };
        red.EscalationOnly = ch.EscalationOnly;
        red.MinSeverity    = ch.MinSeverity;
        red.Ref            = index;
        return red;
    }

    private static string Mask(string? v) => string.IsNullOrEmpty(v) ? string.Empty : SecretMask;
    private static string? Unmask(string? incoming, string? existing) => incoming == SecretMask ? existing : incoming;

    private static Dictionary<string, string>? UnmaskHeaders(Dictionary<string, string>? incoming, Dictionary<string, string>? existing)
    {
        if (incoming is null || existing is null) return incoming;
        return incoming.ToDictionary(
            kv => kv.Key,
            kv => kv.Value == SecretMask && existing.TryGetValue(kv.Key, out var e) ? e : kv.Value);
    }

    private static MaintenanceWindow BuildMaintenance(string? id, MaintenanceRequest req) => new()
    {
        Id              = id ?? (string.IsNullOrEmpty(req.Id) ? Guid.NewGuid().ToString("N")[..8] : req.Id!),
        Name            = string.IsNullOrWhiteSpace(req.Name) ? "Maintenance" : req.Name!,
        Enabled         = req.Enabled,
        DaysOfWeek      = req.DaysOfWeek is > 0 and < 128 ? req.DaysOfWeek : 127,
        StartMinuteUtc  = Math.Clamp(req.StartMinuteUtc, 0, 1439),
        DurationMinutes = Math.Clamp(req.DurationMinutes, 1, 1440),
        MaxSeverity     = Enum.TryParse<AlertSeverity>(req.MaxSeverity, true, out var s) ? s : null,
    };

    private static bool Compare(double v, AlertComparator c, double t) => c switch
    {
        AlertComparator.GreaterThan => v > t, AlertComparator.GreaterOrEqual => v >= t,
        AlertComparator.LessThan => v < t, AlertComparator.LessOrEqual => v <= t, _ => false,
    };

    private static T ParseEnum<T>(string? s, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(s, ignoreCase: true, out var v) ? v : fallback;
}

// ── Request DTOs ────────────────────────────────────────────────────────────────

public sealed class AlertRuleUpsertRequest
{
    public string?  Id          { get; init; }
    public string?  Name        { get; init; }
    public bool     Enabled     { get; init; } = true;
    public string?  Severity    { get; init; }
    public string?  Source      { get; init; }
    public string?  Comparator  { get; init; }
    public double   Threshold   { get; init; } = 1;
    public int      WindowSeconds   { get; init; } = 300;
    public int      ForSeconds      { get; init; }
    public int      CooldownSeconds { get; init; } = 900;
    public int      RepeatSeconds   { get; init; }
    public int      EscalateSeconds { get; init; }
    public string?  Filter      { get; set; }
    /// <summary>
    /// The caller writes a TraceQL filter's strings with escapes (#214). Without it, the text a rule's filter
    /// had before strings had them is read as it was then.
    /// </summary>
    public bool     StringEscapes { get; init; }
    public bool     NoData      { get; init; }
    public string?  Metric      { get; init; }
    public string?  Aggregation { get; init; }
    public double?  Quantile    { get; init; }
    public string[]? GroupBy    { get; init; }
    public Dictionary<string,string>? Labels { get; init; }
    public string?  Service     { get; init; }
    public string?  TraceMetric { get; init; }
    /// <summary>
    /// Trace rules: count the traces that the Traces page lists for these fields (<see cref="AlertTraceSearch"/>). As it came,
    /// because one that is not there is not the same as <c>null</c> (<c>TryReadTraceSearch</c>).
    /// </summary>
    public JsonElement TraceSearch { get; init; }
    public List<ChannelDto>? Channels { get; init; }
    public string?  Template    { get; init; }
    /// <summary>Log rules: what to compute — null is a count of the matching events.</summary>
    public AlertMeasureRequest? Measure { get; init; }
    /// <summary>Log rules with a group-by: one incident per group.</summary>
    public bool     PerGroup    { get; init; }
    public int?     MaxGroups   { get; init; }
    /// <summary><c>POST …/preview</c> only: replay the rule over this much history — 1h, 6h, 24h or 7d.</summary>
    public string?  Range       { get; init; }
}

public sealed class AlertMeasureRequest
{
    /// <summary>count | countOf | sum | min | max | avg.</summary>
    public string? Kind     { get; init; }
    public string? Property { get; init; }
}

/// <summary>What the Logs page is showing — a search, or a <c>select</c> — to make a rule from.</summary>
public sealed class AlertDraftRequest
{
    public string? Query { get; init; }
}

/// <summary>Flat channel payload — avoids polymorphic deserialization of abstract AlertChannel.</summary>
public sealed class ChannelDto
{
    public string? Type     { get; init; }
    /// <summary>
    /// The stored channel this one is, as a response gave it (<see cref="AlertChannel.Ref"/>); a
    /// negative one for a channel added since. Absent: the stored channel at the same position, as
    /// before refs existed.
    /// </summary>
    public int?    Ref      { get; init; }
    // webhook
    public string? Url      { get; init; }
    public Dictionary<string,string>? Headers { get; init; }
    // smtp
    public string? Host     { get; init; }
    public int?    Port     { get; init; }
    public bool?   UseSsl   { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? From     { get; init; }
    public string? To       { get; init; }
    // telegram
    public string? BotToken { get; init; }
    public string? ChatId   { get; init; }
    // slack / discord / teams
    public string? WebhookUrl { get; init; }
    // pagerduty
    public string? RoutingKey { get; init; }
    // routing
    public bool    EscalationOnly { get; init; }
    public string? MinSeverity    { get; init; }  // "Info" | "Warning" | "Critical" | null (any)
    // httpflow
    public List<HttpFlowStep>?          Steps   { get; init; }
    public Dictionary<string, string>?  Secrets { get; init; }
}

public sealed class SilenceRequest
{
    public string? RuleId  { get; init; }
    public int     Minutes { get; init; }
    public string? Reason  { get; init; }
    /// <summary>One group of a rule split by groups, by its id; null silences the whole rule.</summary>
    public string? Group   { get; init; }
}

public sealed class MaintenanceRequest
{
    public string? Id              { get; init; }
    public string? Name            { get; init; }
    public bool    Enabled         { get; init; } = true;
    public int     DaysOfWeek      { get; init; } = 127;
    public int     StartMinuteUtc  { get; init; }
    public int     DurationMinutes { get; init; } = 60;
    public string? MaxSeverity     { get; init; }  // "Info" | "Warning" | "Critical" | null (all)
}

/// <summary>
/// Serialises <see cref="AlertChannel"/> by its runtime type so derived fields
/// (chatId, url, host, and the already-masked secrets) reach the client — the default
/// serializer would emit only the abstract base's <c>type</c>. Deserialisation goes
/// through <see cref="ChannelDto"/>, so <see cref="Read"/> is never exercised.
/// </summary>
public sealed class AlertChannelResponseConverter : JsonConverter<AlertChannel>
{
    public override AlertChannel? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("AlertChannel is read via ChannelDto.");

    public override void Write(Utf8JsonWriter writer, AlertChannel value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, value.GetType(), options);
}
