export type AlertSource     = 'Log' | 'Metric' | 'Trace';
export type AlertSeverity   = 'Info' | 'Warning' | 'Critical';
export type AlertComparator = 'GreaterThan' | 'GreaterOrEqual' | 'LessThan' | 'LessOrEqual';
export type AlertState      = 'Ok' | 'Pending' | 'Firing' | 'NoData';

/** A scheduled recurring silence window. */
export interface MaintenanceWindow {
  id: string;
  name: string;
  enabled: boolean;
  daysOfWeek: number;       // bit 0 = Sunday … bit 6 = Saturday
  startMinuteUtc: number;   // minutes from midnight UTC
  durationMinutes: number;
  maxSeverity?: AlertSeverity | null;  // null = all severities
}
export type TraceMetricKind = 'ErrorRatePct' | 'P50Ms' | 'P95Ms' | 'P99Ms' | 'AvgDurationMs' | 'SpanCount';

/**
 * What a rule computes. A log rule's are the aggregates of `select` on the Logs page: Count, CountOf,
 * Sum, Min, Max, Avg. A trace rule's are over its spans' durations: Count, ErrorRate, P50, P95, P99,
 * Max, Avg.
 */
export type AlertMeasureKind = 'Count' | 'CountOf' | 'Sum' | 'Min' | 'Max' | 'Avg' | 'ErrorRate' | 'P50' | 'P95' | 'P99';

/**
 * A rule's value. Absent on a log rule means `Count`, and every kind but `Count` names a property;
 * a trace rule's names none. A trace rule with a measure is a TraceQL rule; one without is a rule
 * saved before them — a service and a `traceMetric`.
 */
export interface AlertMeasure {
  kind:      AlertMeasureKind;
  property?: string | null;
}

/**
 * The search of a trace rule that counts traces: the Traces page's Filter mode, field by field. The rule counts
 * the traces that the page lists for it, every one of them. A field that is null, blank or not there bounds
 * nothing.
 */
export interface AlertTraceSearch {
  service?:       string | null;
  name?:          string | null;
  status?:        string | null;
  minDurationMs?: number | null;
  maxDurationMs?: number | null;
  httpStatus?:    string | null;
}

// ── Channels ────────────────────────────────────────────────────────────────
export interface AlertChannel {
  type: string;
  /**
   * On a response, the channel's secrets the server cannot read — encrypted with another master key,
   * or damaged: the name of the field (`botToken`), of a webhook's header or of an HTTP flow's variable.
   * Nothing is sent to such a channel. Absent when there are none.
   */
  unreadableSecrets?: string[];
}
export interface WebhookChannel  extends AlertChannel { type: 'webhook';  url: string; headers?: Record<string, string>; }
export interface SmtpChannel     extends AlertChannel { type: 'smtp'; host: string; port: number; useSsl: boolean; username?: string; password?: string; from: string; to: string; }
export interface TelegramChannel extends AlertChannel { type: 'telegram'; botToken: string; chatId: string; }

// ── Rule (as returned by the API) ─────────────────────────────────────────────
export interface AlertRule {
  id:          string;
  name:        string;
  enabled:     boolean;
  severity:    AlertSeverity;
  source:      AlertSource;
  comparator:  AlertComparator;
  threshold:   number;
  window:      string;   // TimeSpan serialized
  for:         string;
  cooldown:    string;
  repeatInterval?: string;
  escalateAfter?: string;
  filter?:     string;
  noData:      boolean;
  metric?:     string;
  aggregation?: string;
  quantile?:   number;
  groupBy?:    string[];
  labels?:     Record<string, string>;
  service?:    string;
  traceMetric: TraceMetricKind;
  traceSearch?: AlertTraceSearch | null;
  channels:    AlertChannel[];
  template?:   string;
  measure?:    AlertMeasure | null;
  perGroup?:   boolean;
  maxGroups?:  number;
}

// ── Upsert request (what the form sends) ──────────────────────────────────────
export interface AlertRuleUpsertRequest {
  id?:           string;
  name:          string;
  enabled:       boolean;
  severity:      AlertSeverity;
  source:        AlertSource;
  comparator:    AlertComparator;
  threshold:     number;
  windowSeconds: number;
  forSeconds:    number;
  cooldownSeconds: number;
  repeatSeconds?: number;
  escalateSeconds?: number;
  filter?:       string;
  /**
   * The filter's TraceQL strings are written with escapes. Without it the server reads the text a rule's
   * filter had before strings had them as it was read then: a page left open over that upgrade sends it.
   */
  stringEscapes: true;
  noData?:       boolean;
  metric?:       string;
  aggregation?:  string;
  quantile?:     number;
  groupBy?:      string[];
  labels?:       Record<string, string>;
  service?:      string;
  traceMetric?:  TraceMetricKind;
  /**
   * Null for a rule that does not count traces, and always sent: where it is missing, the server keeps the
   * search it has stored, for a page left open over the upgrade that knows nothing of it.
   */
  traceSearch:   AlertTraceSearch | null;
  channels?:     AlertChannel[];
  template?:     string;
  measure?:      AlertMeasure | null;
  perGroup?:     boolean;
  maxGroups?:    number;
  /** Preview only: replay the rule over this much history. */
  range?:        PreviewRange;
}

export type PreviewRange = '1h' | '6h' | '24h' | '7d';

// ── Live state / history / silences ───────────────────────────────────────────
export interface AlertStateSnapshot {
  ruleId:       string;
  state:        AlertState;
  lastValue:    number;
  pendingSince?: string;
  lastFiredAt?: string;
  evaluatedAt:  string;
  ackedAt?:     string;
  ackedBy?:     string;
  /** A rule split by groups: its groups, worst first — null when the caller may not view the rule's source. */
  groups?:          AlertGroupState[] | null;
  groupsTotal?:     number;
  groupsFiring?:    number;
  groupsPending?:   number;
  groupsOverLimit?: number;
  /** Groups the last check saw that the rule does not track, past the threshold or not (groupsOverLimit is part of it). */
  groupsNotTracked?: number;
  /** The rule is not evaluated: its filter no longer parses. */
  error?:           string | null;
  /** The checks have been passing the rule by since `since`: no search slot was free, or its store could not answer. */
  skipped?:         AlertSkip | null;
}

/** Why a rule has not been checked, or not decided, and since when. */
export interface AlertSkip {
  /**
   * busy: no search slot; budget: a span read took longer than a check may spend on one rule;
   * partial: the check read only part of the window, and that part left the rule — or, for a rule
   * split by groups, some of the groups it tracks — with no verdict; failed: the check failed, and
   * `error` or the server's log says why.
   */
  reason: 'busy' | 'loading' | 'degraded' | 'closed' | 'budget' | 'partial' | 'failed';
  since:  string;
  /**
   * For `partial` on a rule split by groups: how many of the groups it tracks the last check left
   * with no verdict while it decided the others. Null, or absent, when it decided none.
   */
  groups?: number | null;
  /**
   * For `failed`: the filter's own fault in its words — a regular expression past its clock, the
   * pattern named. Null when the failure was not the filter's, or when the caller may not view the
   * rule's source: the server's log says why.
   */
  error?:  string | null;
}

export interface AlertGroupState {
  id:            string;
  key:           (string | null)[];
  label:         string;
  state:         AlertState;
  /** null: the last check had nothing to compute it from. */
  value:         number | null;
  pendingSince?: string | null;
  firingSince?:  string | null;
  lastFiredAt?:  string | null;
  lastSeen?:     string | null;
  ackedAt?:      string | null;
  ackedBy?:      string | null;
}

export interface AlertHistoryEntry {
  ruleId:    string;
  ruleName:  string;
  severity:  AlertSeverity;
  state:     AlertState;   // Firing or Ok (resolved)
  value:     number;
  threshold: number;
  at:        string;
  /** The group — "" with "(a group)" when the caller may not see which. */
  groupId?:  string | null;
  group?:    string | null;
  /**
   * Why a resolve the rule's own check did not decide happened — an operator's act:
   * "group forgotten by aigerim", "rule changed", "rule disabled", "rule deleted". Null otherwise.
   */
  note?:     string | null;
}

export interface AlertSilence {
  id:        string;
  ruleId:    string;
  reason?:   string;
  until:     string;
  createdAt: string;
  groupId?:  string | null;
  group?:    string | null;
}

export interface AlertPreviewGroup {
  id:        string;
  key:       (string | null)[];
  label:     string;
  value:     number | null;
  wouldFire: boolean;
}

export interface AlertPreviewHistory {
  range:          PreviewRange;
  stepSeconds:    number;
  points:         { at: string; value: number | null; groups: (number | null)[] }[];
  groups:         { id: string; label: string }[];
  firings:        number;
  firingSeconds:  number;
  coveredSeconds: number;
  partial:        boolean;
  partialReason?: string | null;
  busy:           boolean;
  error?:         string | null;
  median?:        number | null;
  p95?:           number | null;
  peak?:          number | null;
}

export interface AlertPreviewResult {
  /** null: the window holds no finite value — no verdict (see previewVerdict). */
  value:     number | null;
  threshold: number;
  wouldFire: boolean;
  groups?:        AlertPreviewGroup[];
  groupsFound?:   number;
  /** How many of all the groups found are past the threshold now — `groups` lists at most 20. */
  groupsPast?:    number;
  scanned?:       number;
  /** The Logs page query the rule reads. */
  query?:         string;
  /** A trace rule's: what this read took — its spans, or the window's per-service statistics. */
  road?:          Exclude<AlertReadRoad, 'statsOrSpans'>;
  /**
   * Of a rule that counts traces, when not all of the window could be read: how many were found. There may be
   * more. It is said also where that decides nothing, and `value` is null.
   */
  atLeast?:       number;
  /** A span read that stopped at its limit: the N of "by the newest N spans of the window". */
  spansRead?:     number;
  /** How much of the window those spans cover, in seconds: from the point where the read stopped to the window's end. */
  spansCoverSeconds?: number;
  /**
   * A trace read that left part of the window's data unread. A span read: a segment the store cannot
   * read, or one it could not open on two asks — it went on to the older ones. A statistics read: part
   * of the window they could not read, its spans missing from the counts. Said beside `spansRead` when
   * a span read stopped at its limit too; alone, it is the read's `partialReason`.
   */
  unreadData?:    boolean;
  /**
   * A statistics read that could not place every span it counted by its start: how many of them may
   * have started outside the window, at most. A value whose threshold lies within what they allow is
   * no verdict then (null).
   */
  outsideAtMost?: number;
  /**
   * The rule is on span durations, and its threshold is one no span read can have reached — each
   * started after the point where the read stopped. A value short of it is no verdict then (null).
   */
  spansShorterThanThreshold?: boolean;
  partial?:       boolean;
  partialReason?: string | null;
  history?:       AlertPreviewHistory;
}

/** A rule an AI assistant proposes over MCP: nothing checks it or sends anything until an admin approves it. */
export interface ProposedRule {
  id:      string;
  /** The MCP profile that proposes it. */
  profile: string;
  /** Why, in the assistant's words. */
  why:     string;
  savedAt: string;
  rule:    AlertRule;
}

/** What `POST /api/alerts/validate` and a refused save say about a rule. */
export interface AlertRuleError {
  error: string;
  field?: 'filter' | 'measure' | 'groupBy' | 'metric' | 'aggregation' | 'quantile' | 'labels' | 'traceSearch' | 'channels' | 'range' | null;
}

/**
 * Where a trace rule's numbers come from: `spans` — the window's spans, up to the newest 10 000 —
 * or `stats` — the window's per-service statistics, every span that started in it with no span limit,
 * which a rule they can answer reads first. `statsOrSpans`, from the save check only: such a rule
 * before a read — the statistics; its spans when they cannot vouch for the window and one read takes
 * it; the statistics, saying what they could not vouch for, when it cannot. `traces` — the list of the
 * window's traces, for a rule that counts them.
 */
export type AlertReadRoad = 'stats' | 'spans' | 'statsOrSpans' | 'traces';

/** What `POST /api/alerts/validate` says of a rule it accepts. */
export interface AlertValidation {
  ok: true;
  /** A log rule read as a select: the Logs page query. */
  query?: string | null;
  /** A trace rule's road: its spans, or — for a rule the statistics can answer — the statistics or its spans. */
  road?: Exclude<AlertReadRoad, 'stats'> | null;
}

/** A Logs page query taken apart by the server's own parser. */
export interface AlertDraft {
  filter:   string | null;
  measures: { kind: AlertMeasureKind; property: string | null; column: string }[];
  groupBy:  string[];
}
