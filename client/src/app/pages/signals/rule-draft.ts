import {
  AlertChannel, AlertComparator, AlertMeasureKind, AlertPreviewResult, AlertRule, AlertRuleUpsertRequest, AlertSeverity,
  AlertSource, AlertTraceSearch, TraceMetricKind,
} from '../../core/models/alert.model';
import { metricFiltersText } from '../../shared/utils/metric-filters';
import { TraceFilterFields, asTheListReads } from '../../shared/utils/traceql';

/** What a stored secret comes back as: the server keeps the stored value when it gets this back. */
export const SECRET_MASK = '********';

/**
 * A rule as the editor holds it, and the one place a rule becomes a request and back.
 *
 * <p>Every field of a rule travels through here, the ones the editor does not show included —
 * a metric rule's labels and group-by, a webhook's headers. The page used to build a request
 * from the fields its form had, and so a save, or the list's enable switch, quietly erased the
 * rest: a webhook lost its <code>Authorization</code> header, a metric rule its label filters.</p>
 */

export type ChannelType = 'webhook' | 'smtp' | 'telegram' | 'slack' | 'discord' | 'teams' | 'pagerduty' | 'httpflow';

export interface HeaderKV     { key: string; value: string; }
export interface ExtractDraft { var: string; source: string; expr: string; }
export interface StepDraft    { name: string; method: string; url: string; headers: HeaderKV[]; bodyType: string; body: string; extracts: ExtractDraft[]; }
export interface SecretKV     { name: string; value: string; }

export interface ChannelDraft {
  type: ChannelType;
  /**
   * The channel's place in the stored rule, as the server gave it; null for a channel added
   * here. Sent back, it tells the server which stored channel a hidden secret is kept from —
   * so removing a channel before it does not hand its secrets to the next one.
   */
  ref: number | null;
  url: string;
  /** Webhook headers; a stored value comes back masked and goes back masked, which keeps it. */
  headers: HeaderKV[];
  host: string; port: number; useSsl: boolean; username: string; password: string; from: string; to: string;
  botToken: string; chatId: string;
  webhookUrl: string; routingKey: string;
  escalationOnly: boolean; minSeverity: string;
  steps: StepDraft[]; secrets: SecretKV[];
  /** The stored secrets the server cannot read, by name (`AlertChannel.unreadableSecrets`). */
  unreadable: string[];
}

export interface RuleDraft {
  id?: string;
  name: string;
  enabled: boolean;
  severity: AlertSeverity;
  source: AlertSource;
  comparator: AlertComparator;
  threshold: number;
  windowSeconds: number;
  forSeconds: number;
  cooldownSeconds: number;
  repeatSeconds: number;
  escalateSeconds: number;
  // Log, and a TraceQL rule
  /** A log rule's filter, in the Logs page language; a TraceQL rule's, in TraceQL. */
  filter: string;
  noData: boolean;
  measureKind: AlertMeasureKind;
  measureProperty: string;
  /** Log rules: the split keys. TraceQL rules: span fields and attributes. Metric rules: label keys. */
  groupBy: string[];
  perGroup: boolean;
  maxGroups: number;
  // Metric
  metric: string;
  aggregation: string;
  quantile: number;
  labels: Record<string, string> | null;
  // Trace
  /**
   * The fields of the Traces page's Filter mode, of a rule that counts the traces the page lists for them: it
   * has no filter, measure or keys. Null for every other rule.
   */
  traceSearch: TraceFilterFields | null;
  /**
   * Of a stored rule that counts traces: its search, as it is sent, and the TraceQL text that the server wrote
   * beside it. It goes back with that search, as a server of an earlier release reads nothing else of the rule.
   */
  near: { search: string; filter: string } | null;
  /**
   * A trace rule saved before TraceQL rules: a service (or every one) and a statistic, kept as it is.
   * Every other trace rule without a search is a TraceQL rule — a filter, a measure and keys.
   */
  legacyTrace: boolean;
  service: string;
  traceMetric: TraceMetricKind;
  // Notification
  template: string;
  channels: ChannelDraft[];
}

export const DEFAULT_MAX_GROUPS = 20;
export const MAX_GROUPS_LIMIT   = 100;

export function blankDraft(): RuleDraft {
  return {
    name: '', enabled: true, severity: 'Warning', source: 'Log',
    comparator: 'GreaterOrEqual', threshold: 1,
    windowSeconds: 300, forSeconds: 0, cooldownSeconds: 900, repeatSeconds: 0, escalateSeconds: 0,
    filter: '', noData: false, measureKind: 'Count', measureProperty: '',
    groupBy: [], perGroup: true, maxGroups: DEFAULT_MAX_GROUPS,
    metric: '', aggregation: 'quantile', quantile: 0.95, labels: null,
    traceSearch: null, near: null, legacyTrace: false, service: '', traceMetric: 'ErrorRatePct',
    template: '', channels: [],
  };
}

export function newChannel(type: ChannelType): ChannelDraft {
  return {
    type, ref: null, url: '', headers: [], host: '', port: 587, useSsl: true, username: '', password: '', from: '', to: '',
    botToken: '', chatId: '', webhookUrl: '', routingKey: '', escalationOnly: false, minSeverity: '', steps: [], secrets: [], unreadable: [],
  };
}

export function ruleToDraft(r: AlertRule): RuleDraft {
  return {
    id: r.id, name: r.name, enabled: r.enabled, severity: r.severity, source: r.source,
    comparator: r.comparator, threshold: r.threshold,
    windowSeconds: secondsOf(r.window, 300), forSeconds: secondsOf(r.for, 0), cooldownSeconds: secondsOf(r.cooldown, 900),
    repeatSeconds: secondsOf(r.repeatInterval, 0), escalateSeconds: secondsOf(r.escalateAfter, 0),
    // The text that is stored beside a search is not the rule's own (near).
    filter: r.traceSearch ? '' : r.filter ?? '', noData: r.noData,
    measureKind: r.measure?.kind ?? 'Count', measureProperty: r.measure?.property ?? '',
    // A log rule's group-by splits it only with a measure or a split (the server's rule): keys a
    // rule saved before measures existed carries, and never read, are not shown as a split — and
    // go when it is saved, which changes nothing it does. A trace rule saved before TraceQL rules
    // reads no keys at all.
    groupBy: (r.source === 'Log' && !r.measure && !r.perGroup) || (r.source === 'Trace' && !r.measure)
      ? [] : [...(r.groupBy ?? [])],
    // A rule saved before groups existed has none to split; a split is on by default for new ones.
    perGroup: r.perGroup ?? false,
    maxGroups: r.maxGroups ?? DEFAULT_MAX_GROUPS,
    // The server stores an aggregation in lower case; one stored before it did reads as the same.
    metric: r.metric ?? '', aggregation: (r.aggregation || 'last').toLowerCase(), quantile: r.quantile ?? 0.95,
    labels: r.labels ? { ...r.labels } : null,
    traceSearch: r.traceSearch ? fieldsOfSearch(r.traceSearch) : null,
    near: r.traceSearch ? { search: JSON.stringify(searchOfFields(fieldsOfSearch(r.traceSearch))), filter: r.filter ?? '' } : null,
    legacyTrace: r.source === 'Trace' && !r.measure,
    service: r.service ?? '', traceMetric: r.traceMetric,
    template: r.template ?? '',
    channels: r.channels.map(channelToDraft),
  };
}

/** A log rule that counts with no groups: sent with no measure, read the way every log rule was. */
export function isPlainCount(d: RuleDraft): boolean {
  return d.measureKind === 'Count' && !d.measureProperty.trim() && d.groupBy.length === 0;
}

/**
 * A trace rule set by a TraceQL filter and a measure — every one that neither counts traces nor was saved
 * before such rules.
 */
export function isTraceQuery(d: RuleDraft): boolean {
  return d.source === 'Trace' && !d.legacyTrace && !d.traceSearch;
}

/** A trace rule that counts the traces the Traces page lists for its fields. */
export function isTraceCount(d: RuleDraft): boolean {
  return d.source === 'Trace' && !!d.traceSearch;
}

/** A rule's search as the fields of the Traces page. */
export function fieldsOfSearch(s: AlertTraceSearch): TraceFilterFields {
  return {
    service: s.service ?? '', name: s.name ?? '', status: s.status ?? '',
    minMs: s.minDurationMs ?? null, maxMs: s.maxDurationMs ?? null, http: s.httpStatus ?? '',
  };
}

function searchOfFields(f: TraceFilterFields): AlertTraceSearch {
  return {
    service: asTheListReads(f.service) || null, name: asTheListReads(f.name) || null, status: f.status || null,
    minDurationMs: f.minMs, maxDurationMs: f.maxMs, httpStatus: f.http || null,
  };
}

export function draftToRequest(d: RuleDraft): AlertRuleUpsertRequest {
  const log = d.source === 'Log';
  const tql = isTraceQuery(d);
  const legacyTrace = d.source === 'Trace' && d.legacyTrace;
  const traceSearch = d.source === 'Trace' && d.traceSearch ? searchOfFields(d.traceSearch) : null;
  /**
   * As long as the search is the stored one, what is stored beside it goes with it: when a page that was open
   * while the server went back to an earlier release turns the rule off, it stays the rule that it is there. For
   * another search the server writes the text anew.
   */
  const near = traceSearch && d.near?.search === JSON.stringify(traceSearch) ? d.near.filter : undefined;
  /** The rules a group-by splits: a log rule, a TraceQL rule, a metric rule. */
  const keyed = (log || tql || d.source === 'Metric') && d.groupBy.length > 0;
  return {
    id: d.id, name: d.name, enabled: d.enabled, severity: d.severity, source: d.source,
    comparator: d.comparator, threshold: +d.threshold,
    windowSeconds: +d.windowSeconds, forSeconds: +d.forSeconds, cooldownSeconds: +d.cooldownSeconds,
    repeatSeconds: +d.repeatSeconds, escalateSeconds: +d.escalateSeconds,
    filter: log || tql ? d.filter : near,
    stringEscapes: true,
    noData: log ? d.noData : undefined,
    // Sent for every split, a count's included: on a log rule a group-by takes effect with a
    // measure (or a per-group split), so "the worst group's count" says Count explicitly. A
    // TraceQL rule always has one: it is what makes it one.
    measure: log && !isPlainCount(d) ? { kind: d.measureKind, property: d.measureProperty.trim() || null }
      : tql ? { kind: d.measureKind, property: null }
      : near !== undefined ? { kind: 'Count', property: null }
      : undefined,
    groupBy: keyed ? [...d.groupBy] : undefined,
    perGroup: keyed ? d.perGroup : undefined,
    maxGroups: keyed ? clampGroups(d.maxGroups) : undefined,
    metric: d.source === 'Metric' ? d.metric.trim() : undefined,
    aggregation: d.source === 'Metric' ? d.aggregation : undefined,
    quantile: d.source === 'Metric' && d.aggregation === 'quantile' ? +d.quantile : undefined,
    labels: d.source === 'Metric' && d.labels ? { ...d.labels } : undefined,
    service: legacyTrace ? d.service : undefined,
    traceMetric: legacyTrace ? d.traceMetric : undefined,
    traceSearch,
    template: d.template || undefined,
    channels: d.channels.map(draftToChannel),
  };
}

/** A stored rule sent back whole — the list's enable switch changes one field and keeps the rest. */
export function ruleToRequest(r: AlertRule): AlertRuleUpsertRequest {
  return draftToRequest(ruleToDraft(r));
}

/**
 * The rule as validate and the preview need it: its definition and condition, without the
 * channels and template — nothing to read there, and no secret typed into a channel goes out
 * with every keystroke — and without the text that is stored beside a search: only a save is held against the
 * stored rule, and elsewhere a text that another release wrote would be taken for a filter of the rule's own.
 */
export function definitionOnly(req: AlertRuleUpsertRequest): AlertRuleUpsertRequest {
  return { ...req, channels: [], template: undefined, ...(req.traceSearch ? { filter: undefined, measure: undefined } : {}) };
}

/**
 * The preview's verdict. A `null` value means there is nothing to decide on: the window holds no
 * finite value (every point NaN or infinite, #92) — "no data" — or a read that stopped short of
 * the window cannot decide the rule — a count's floor that proves nothing, a log measure read in
 * part — "no verdict". Either way the server evaluates nothing and leaves the rule's state alone,
 * so the preview claims no verdict either — "ok" there read as "this rule would resolve". A trace
 * rule's measure over the newest spans read is a value, and decides.
 */
export function previewVerdict(p: AlertPreviewResult): string {
  return p.value == null ? (p.partial || p.outsideAtMost ? 'no verdict' : 'no data') : p.wouldFire ? 'WOULD FIRE' : 'ok';
}

/** How long ago: "42s ago", "12 min ago", "3h ago". */
export function fmtAgo(iso?: string | null, suffix = true): string {
  if (!iso) return '—';
  const d = Date.now() - new Date(iso).getTime();
  const text = d < 60_000 ? Math.round(d / 1000) + 's'
    : d < 3_600_000 ? Math.round(d / 60_000) + ' min'
    : d < 86_400_000 ? Math.round(d / 3_600_000) + 'h'
    : Math.round(d / 86_400_000) + 'd';
  return suffix ? text + ' ago' : text;
}

/**
 * A value a rule read: whole numbers with separators, others to the precision they need — a
 * measure under 1 keeps its digits (0.0042, not 0).
 */
export function fmtValue(v: number | null | undefined): string {
  if (v == null || !Number.isFinite(v)) return '—';
  if (Number.isInteger(v)) return v.toLocaleString('en-US');
  return Math.abs(v) >= 1 ? v.toLocaleString('en-US', { maximumFractionDigits: 2 }) : `${+v.toPrecision(3)}`;
}

/** A threshold as it was written — never rounded: 0.005 is not 0.01. */
export function fmtThreshold(v: number): string {
  return v.toLocaleString('en-US', { maximumFractionDigits: 20 });
}

/** The quantiles the editor offers. */
export const QUANTILES: readonly number[] = [0.5, 0.9, 0.95, 0.99];

/** A quantile by its percentile: p50, p95, p99.9 — not rounded to a whole one, which made 0.999 a p100. */
export function quantileLabel(q: number): string {
  return `p${+(q * 100).toFixed(4)}`;
}

/**
 * How much of the window a span read covers — from the point where the read stopped to the
 * window's end — as the notification writes it (AlertReading.Duration), rounded down: "40 ms",
 * "4.2 s", "42 s", "3 min 20 s", "2 h 5 min".
 */
export function fmtCover(seconds: number): string {
  if (seconds < 1) return `${Math.max(1, Math.floor(seconds * 1000))} ms`;
  if (seconds < 10) return `${Math.floor(seconds * 10) / 10} s`;
  if (seconds < 60) return `${Math.floor(seconds)} s`;
  if (seconds < 3600) {
    const m = Math.floor(seconds / 60), s = Math.floor(seconds % 60);
    return s ? `${m} min ${s} s` : `${m} min`;
  }
  const h = Math.floor(seconds / 3600), m = Math.floor((seconds % 3600) / 60);
  return m ? `${h} h ${m} min` : `${h} h`;
}

export function clampGroups(n: number): number {
  return Math.min(MAX_GROUPS_LIMIT, Math.max(1, Math.round(+n || DEFAULT_MAX_GROUPS)));
}

/** "hh:mm:ss" or "d.hh:mm:ss" — a .NET TimeSpan as the API writes it — in seconds. */
export function secondsOf(ts: string | undefined, fallback: number): number {
  if (!ts) return fallback;
  const m = ts.match(/(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})/);
  if (!m) return fallback;
  return +(m[1] ?? 0) * 86400 + +m[2] * 3600 + +m[3] * 60 + +m[4];
}

function channelToDraft(c: AlertChannel): ChannelDraft {
  const x = c as AlertChannel & Record<string, any>;
  return {
    type: x.type as ChannelType, ref: typeof x['ref'] === 'number' ? x['ref'] : null, url: x['url'] ?? '',
    headers: Object.entries((x['headers'] as Record<string, string> | undefined) ?? {}).map(([key, value]) => ({ key, value })),
    host: x['host'] ?? '', port: x['port'] ?? 587, useSsl: x['useSsl'] ?? true,
    username: x['username'] ?? '', password: x['password'] ?? '', from: x['from'] ?? '', to: x['to'] ?? '',
    botToken: x['botToken'] ?? '', chatId: x['chatId'] ?? '',
    webhookUrl: x['webhookUrl'] ?? '', routingKey: x['routingKey'] ?? '',
    escalationOnly: x['escalationOnly'] ?? false, minSeverity: x['minSeverity'] ?? '',
    steps: ((x['steps'] as any[] | undefined) ?? []).map(s => ({
      name: s.name ?? '', method: s.method ?? 'POST', url: s.url ?? '',
      headers: (s.headers ?? []).map((h: any) => ({ key: h.key ?? '', value: h.value ?? '' })),
      bodyType: s.bodyType ?? 'none', body: s.body ?? '',
      extracts: (s.extracts ?? []).map((e: any) => ({ var: e.var ?? '', source: e.source ?? 'json', expr: e.expr ?? '' })),
    })),
    secrets: Object.entries((x['secrets'] as Record<string, string> | undefined) ?? {}).map(([name, value]) => ({ name, value })),
    unreadable: c.unreadableSecrets ?? [],
  };
}

/**
 * The secrets for which the channel gets nothing, in words — "the bot token", "the header Authorization" —
 * as the card stands: one typed anew, or taken out with its header, is no longer among them.
 */
export function unreadableIn(c: ChannelDraft): string[] {
  const hidden = (name: string): string | null => {
    switch (c.type) {
      case 'webhook':   return c.headers.some(h => h.key === name && h.value === SECRET_MASK) ? `the header ${name}` : null;
      case 'httpflow':  return c.secrets.some(s => s.name === name && s.value === SECRET_MASK) ? `the secret ${name}` : null;
      case 'telegram':  return c.botToken === SECRET_MASK ? 'the bot token' : null;
      // A mail server that is given no user name is not given the password either.
      case 'smtp':      return c.username && c.password === SECRET_MASK ? 'the password' : null;
      case 'pagerduty': return c.routingKey === SECRET_MASK ? 'the routing key' : null;
      default:          return c.webhookUrl === SECRET_MASK ? 'the webhook URL' : null;
    }
  };
  return c.unreadable.map(hidden).filter(s => s !== null);
}

function draftToChannel(c: ChannelDraft): AlertChannel {
  // -1: a channel added here — no stored channel to keep a hidden value from.
  const esc = { ref: c.ref ?? -1, escalationOnly: c.escalationOnly, minSeverity: c.minSeverity || undefined };
  switch (c.type) {
    case 'webhook': {
      const headers = c.headers.filter(h => h.key.trim());
      return {
        type: 'webhook', url: c.url, ...esc,
        headers: headers.length ? Object.fromEntries(headers.map(h => [h.key.trim(), h.value])) : undefined,
      } as AlertChannel;
    }
    case 'telegram':  return { type: 'telegram', botToken: c.botToken, chatId: c.chatId, ...esc } as AlertChannel;
    case 'slack':     return { type: 'slack', webhookUrl: c.webhookUrl, ...esc } as AlertChannel;
    case 'discord':   return { type: 'discord', webhookUrl: c.webhookUrl, ...esc } as AlertChannel;
    case 'teams':     return { type: 'teams', webhookUrl: c.webhookUrl, ...esc } as AlertChannel;
    case 'pagerduty': return { type: 'pagerduty', routingKey: c.routingKey, ...esc } as AlertChannel;
    case 'httpflow':  return {
      type: 'httpflow', ...esc,
      steps: c.steps.map(s => ({
        name: s.name, method: s.method, url: s.url,
        headers: s.headers.filter(h => h.key.trim()),
        bodyType: s.bodyType, body: s.body || undefined,
        extracts: s.extracts.filter(e => e.var.trim()),
      })),
      secrets: Object.fromEntries(c.secrets.filter(x => x.name.trim()).map(x => [x.name.trim(), x.value])),
    } as AlertChannel;
    default: return {
      type: 'smtp', host: c.host, port: +c.port, useSsl: c.useSsl, username: c.username, password: c.password,
      from: c.from, to: c.to, ...esc,
    } as AlertChannel;
  }
}

/** What a trace rule may compute, over the matching spans: the editor's choices, in its words. */
export const TRACE_MEASURES: readonly { kind: AlertMeasureKind; label: string }[] = [
  { kind: 'Count', label: 'count of spans' }, { kind: 'ErrorRate', label: 'error rate, %' },
  { kind: 'P50', label: 'p50 duration' }, { kind: 'P95', label: 'p95 duration' }, { kind: 'P99', label: 'p99 duration' },
  { kind: 'Max', label: 'max duration' }, { kind: 'Avg', label: 'average duration' },
];

/** A trace rule's measure as the rule list and the notifications write it: `count`, `error rate %`, `p95(duration)`. */
export function traceMeasureText(kind: AlertMeasureKind | undefined): string {
  switch (kind ?? 'Count') {
    case 'Count':     return 'count';
    case 'ErrorRate': return 'error rate %';
    default:          return `${(kind ?? 'Count').toLowerCase()}(duration)`;
  }
}

/** The unit of a trace rule's value: ms for a duration, % for an error rate, none for a count. */
export function traceMeasureUnit(kind: AlertMeasureKind | undefined): string {
  return kind === 'ErrorRate' ? '%' : !kind || kind === 'Count' ? '' : 'ms';
}

/**
 * A metric rule's query as the Metrics page would show it — metric, aggregation, label filter and
 * group-by: `kafka.consumer.lag · max · topic=payments · group by partition`.
 */
export function metricQueryText(d: Pick<RuleDraft, 'metric' | 'aggregation' | 'quantile' | 'labels' | 'groupBy'>): string {
  const agg = d.aggregation === 'quantile' ? quantileLabel(d.quantile) : d.aggregation;
  const parts = [d.metric, agg];
  const labels = metricFiltersText(d.labels);
  if (labels) parts.push(labels);
  if (d.groupBy.length) parts.push(`group by ${d.groupBy.join(', ')}`);
  return parts.join(' · ');
}

/** What a log rule computes, as the Logs page writes it: `count`, `avg(Elapsed)`. */
export function measureText(kind: AlertMeasureKind | undefined, property: string | null | undefined): string {
  switch (kind ?? 'Count') {
    case 'Count':   return 'count';
    case 'CountOf': return `count(${property ?? ''})`;
    default:        return `${(kind ?? 'Count').toLowerCase()}(${property ?? ''})`;
  }
}
