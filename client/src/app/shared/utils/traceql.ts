/**
 * The search of the Traces page, for the places that share it with an alert rule: what its TraceQL field
 * suggests, and the fields of its Filter mode, as the page's address has them, as words, and as TraceQL.
 * Nothing here reads TraceQL — the server's parser does, for the page and for a rule alike.
 */

/**
 * The TraceQL vocabulary the Ctrl+Space autocomplete offers: intrinsics and the root test, what a
 * span says besides its attributes, common OTel span attributes (dotted), status/kind enum values,
 * and the comparison/boolean operators — the regular-expression pair among them. The popup completes
 * the word under the caret ({@link TRACEQL_WORD}) and shows the first 40 candidates; an operator is no
 * word, so it is offered only with nothing typed, as one of the first 40. What stands behind the
 * operators is offered to whoever begins to type it.
 */
export const TRACEQL_TOKENS: readonly string[] = [
  // intrinsics; `nestedSetParent < 0` is the root test
  'status', 'duration', 'name', 'service', 'kind', 'nestedSetParent',
  // the span's events, a recorded exception among them, and the text of its status
  'event:name', 'event.exception.type', 'event.exception.message', 'statusMessage',
  // common span / resource attributes
  '.http.status_code', '.http.request.method', '.http.route', '.http.response.status_code',
  '.rpc.method', '.rpc.service', '.db.system', '.db.statement', '.messaging.system', '.error',
  // enum values
  'error', 'ok', 'unset',
  'server', 'client', 'producer', 'consumer', 'internal',
  // operators / duration units
  '&&', '||', '=', '!=', '=~', '!~', '>', '>=', '<', '<=', 'ms', 's',
  // less common attributes, past the first 40
  '.http.target', '.http.url', '.db.name', '.net.peer.name',
];

/** The word of a query under the caret, which a suggestion replaces: a name has dots and hyphens in it, and `event:name` a colon. */
export const TRACEQL_WORD = /[.A-Za-z_][A-Za-z0-9_.:-]*$/;

/**
 * What a trace rule may split by, as TraceQL names it: the span's fields, then the common
 * attributes. Not <code>duration</code>: it is what a measure reads.
 */
export const TRACEQL_KEYS: readonly string[] = [
  'service', 'name', 'kind', 'status', ...TRACEQL_TOKENS.filter(t => t.startsWith('.')),
];

/**
 * An attribute of a span's event as a query names it: `event.` and its key. Null for one that no query can ask for: a key with a
 * sign that no name has in TraceQL, and `name`, for `event.name` is how the event itself is called.
 */
export function eventAttribute(key: string): string | null {
  return /^[\p{L}\p{Nd}_-][\p{L}\p{Nd}_.-]*$/u.test(key) && key.toLowerCase() !== 'name' ? `event.${key}` : null;
}

/**
 * A text as a TraceQL string: in double quotes, what they cannot hold as it is escaped by Go's
 * rules, as the server reads it and as it writes one itself (<code>TraceQLString.Quote</code>). Any
 * text has one.
 */
export function tqlString(value: string): string {
  return `"${value.replace(/["\\\x00-\x1f\x7f]/g, c =>
    ESCAPES[c] ?? `\\x${c.charCodeAt(0).toString(16).padStart(2, '0')}`)}"`;
}

const ESCAPES: Readonly<Record<string, string>> = { '"': '\\"', '\\': '\\\\', '\n': '\\n', '\r': '\\r', '\t': '\\t' };

/**
 * A text as a TraceQL string that a pattern reads as written: in backticks, where a backslash stands
 * for itself — `\.` is a dot — unless the text holds a backtick, or a carriage return, which a
 * backtick string drops, or a line feed, which the editor's one-line filter field drops on its first
 * edit; in double quotes otherwise, escaped as {@link tqlString} escapes them.
 */
export function tqlPatternString(pattern: string): string {
  return pattern.includes('\\') && !/[`\r\n]/.test(pattern) ? `\`${pattern}\`` : tqlString(pattern);
}

/**
 * The span name the Filter mode matches — a part of the name, in any case — as a TraceQL condition
 * that asks the same: an anchored, case-blind pattern (`=~`) of anything, the text with every sign a
 * pattern reads escaped, and anything. `name =~ ".*pay.*"`, `name =~ \`.*pay\.v2.*\``.
 */
export function nameCondition(name: string): string {
  return `name =~ ${tqlPatternString(`.*${name.replace(/[\\^$.*+?()[\]{}|]/g, '\\$&')}.*`)}`;
}

/** A duration bound as a TraceQL condition: the number of milliseconds as the page sends it to the list. */
function durationCondition(op: '>=' | '<=', ms: number): string {
  return `duration ${op} ${String(ms)}ms`;
}

/** The condition that asks for a trace's root span: what makes a count of spans a count of traces. */
const ROOT_CONDITION = 'nestedSetParent < 0';

/**
 * The Traces page's Filter mode, field by field, as its bar holds them. The list reads a service and a
 * name as they are sent, spaces around them too, and a blank one as none ({@link asTheListReads}).
 */
export interface TraceFilterFields {
  /** Any of the trace's spans has it. */
  service: string;
  /** Matched by the bar as a part of the root span's name, in any case. */
  name: string;
  /** 'Ok' or 'Error' — 'Unset' too, off the page's address; '' for any. */
  status: string;
  /**
   * The root span's duration, as the bar holds the bounds, in milliseconds, both ends included: the
   * list applies any bound it is sent — 0 and a part of a millisecond as well — and refuses a negative
   * one (D7). NaN for a field holding text that is no number.
   */
  minMs: number | null;
  maxMs: number | null;
  /** The root span's: a code ('500') or a class ('5xx'); '' for any. */
  http: string;
}

/** No field is set: every trace. */
export const NO_FILTERS: Readonly<TraceFilterFields> = { service: '', name: '', status: '', minMs: null, maxMs: null, http: '' };

/** The statuses the list reads, as it names them. */
export const TRACE_STATUSES: readonly string[] = ['Unset', 'Ok', 'Error'];

/** What the HTTP menu offers: a class or one code. */
export const TRACE_HTTP_STATUSES: readonly string[] = ['2xx', '4xx', '5xx', '400', '401', '403', '404', '500', '502', '503'];

/** The names that the fields have in the page's address. */
type FilterParams = Record<'svc' | 'name' | 'status' | 'http' | 'min' | 'max', string | null>;

/**
 * The fields as the page's address has them: null for one that is not set, and for a bound whose text is no
 * number.
 */
export function filtersToParams(f: TraceFilterFields): FilterParams {
  const bound = (ms: number | null) => ms != null && Number.isFinite(ms) ? String(ms) : null;
  return { svc: f.service || null, name: f.name || null, status: f.status || null, http: f.http || null, min: bound(f.minMs), max: bound(f.maxMs) };
}

/**
 * The fields off an address. A status or an HTTP status that the list does not know stands as it is, for the
 * list to refuse.
 */
export function filtersFromParams(q: { get(name: string): string | null }): TraceFilterFields {
  return {
    service: q.get('svc') ?? '', name: q.get('name') ?? '', status: statusFromUrl(q.get('status')),
    minMs: boundFromUrl(q.get('min')), maxMs: boundFromUrl(q.get('max')), http: (q.get('http') ?? '').trim(),
  };
}

/**
 * A Min or Max ms off the page's address: the number it spells, or null — no bound — for a blank
 * value (`?max=%20`, and `?max=+`, which an address reads as a space) and for text that spells no
 * finite number (`?max=abc`). `+text` made the first 0, "at most 0 ms", and the second NaN, which
 * went to the server and back into the address.
 */
function boundFromUrl(text: string | null): number | null {
  const t = text?.trim();
  if (!t) return null;
  const ms = +t;
  return Number.isFinite(ms) ? ms : null;
}

/**
 * A status off the page's address, as the status menu names it: the list reads its three names in
 * any case, and the menu only as they are. Any other text stands as it is, for the list to refuse.
 */
function statusFromUrl(text: string | null): string {
  const t = text?.trim() ?? '';
  return TRACE_STATUSES.find(s => s.toLowerCase() === t.toLowerCase()) ?? t;
}

/**
 * A service or a name as the list reads it: none when blank, else the text as it is, spaces around it
 * included — the server trims neither (`NullIfEmpty`), so `pay ` lists the roots whose name holds
 * "pay " and not `GET /pay`. A status and an HTTP status it does trim.
 */
export function asTheListReads(text: string): string {
  return text.trim() ? text : '';
}

/**
 * The Filter mode's fields as TraceQL, as near to them as it comes: for the history of searches, and to go on
 * from in TraceQL. The list shows TRACES: by their root span's name, duration and HTTP code, and by a service
 * or an error on any of their spans. A query matches SPANS, each of which meets every condition on its own. So
 * the root's fields go over with the root test first ({@link ROOT_CONDITION}), and the query matches one span a
 * trace, its root — but not beside a service: a service deep in the traces has no root span, and the query
 * would find nothing. A minimum of 0 bounds nothing, and adds the root test alone: the list leaves out a trace
 * whose root it has not read, at any bound. Then, in the bar's order, the service and the status as they are,
 * the name as the list matches it ({@link nameCondition}), the durations inclusive, as the page sends them
 * ({@link durationCondition}), and an HTTP class as the range of codes it stands for. '' when no field is set.
 *
 * <p>Asked only of a search the list takes ({@link listRefuses}): an HTTP status that is neither a
 * code nor a class goes over as nothing.</p>
 */
export function traceqlFromFilters(f: TraceFilterFields): string {
  const parts: string[] = [];
  const service = asTheListReads(f.service), name = asTheListReads(f.name), http = f.http.trim();

  if (!service && (name || f.minMs != null || f.maxMs != null || http)) parts.push(ROOT_CONDITION);
  if (service) parts.push(`service = ${tqlString(service)}`);
  if (f.status) parts.push(`status = ${f.status.toLowerCase()}`);
  if (name) parts.push(nameCondition(name));
  if (f.minMs != null && f.minMs !== 0) parts.push(durationCondition('>=', f.minMs));
  if (f.maxMs != null) parts.push(durationCondition('<=', f.maxMs));
  const cls = /^([1-5])xx$/i.exec(http);
  if (cls) parts.push(`.http.status_code >= ${cls[1]}00 && .http.status_code < ${+cls[1] + 1}00`);
  else if (/^\d+$/.test(http)) parts.push(`.http.status_code = ${http}`);

  return parts.length ? `{ ${parts.join(' && ')} }` : '';
}

/** The longest a span can last, `long.MaxValue` nanoseconds. */
const LONGEST_SPAN_NS = 9_223_372_036_854_775_807n;

/**
 * A duration bound as the list reads it — the text the page sends, `String(ms)` — in whole
 * nanoseconds, rounded as the server rounds (`DurationBound`): the least at or above the value, for a
 * minimum, and the greatest at or below it, for a maximum. 'negative' and 'too-large' — past the
 * longest a span can last — for a bound the list refuses; null for no number.
 */
export function boundNanos(ms: number): { atLeast: bigint; atMost: bigint } | 'negative' | 'too-large' | null {
  if (!Number.isFinite(ms)) return null;
  const m = /^(-?)(\d+)(?:\.(\d+))?(?:e([+-]\d+))?$/.exec(String(ms));
  if (!m) return null;
  const [, sign, whole, part = '', exponent = '0'] = m;
  const digits = (whole + part).replace(/^0+/, '');
  if (!digits) return { atLeast: 0n, atMost: 0n };   // 0 and -0, either way
  if (sign) return 'negative';
  const k = Number(exponent) - part.length + 6;      // the digits × 10^k nanoseconds
  const n = BigInt(digits);
  const atMost = k >= 0 ? n * 10n ** BigInt(k) : n / 10n ** BigInt(-k);
  const inPart = k < 0 && n % 10n ** BigInt(-k) !== 0n;
  if (atMost > LONGEST_SPAN_NS || (inPart && atMost === LONGEST_SPAN_NS)) return 'too-large';
  return { atLeast: inPart ? atMost + 1n : atMost, atMost };
}

/**
 * The search the list refuses (D7), with the words it says why in: a bound that is no number,
 * negative, past the longest a span can last, or a minimum above the maximum as the list rounds them
 * — a part of a nanosecond, so two bounds inside one are refused too; a status none of the three it
 * reads; an HTTP status neither a class, 1xx to 5xx, nor a code from 100 to 599. Neither goes into a
 * rule, which would count 0 for ever, nor into the history, where it would replay as an empty list.
 */
export function listRefuses(f: TraceFilterFields): boolean {
  const status = f.status.trim(), http = f.http.trim();
  if (status && !/^(unset|ok|error)$/i.test(status)) return true;
  if (http && !/^[1-5](xx|\d\d)$/i.test(http)) return true;
  const min = f.minMs == null ? undefined : boundNanos(f.minMs);
  const max = f.maxMs == null ? undefined : boundNanos(f.maxMs);
  if (min === null || min === 'negative' || min === 'too-large' || max === null || max === 'negative' || max === 'too-large') return true;
  return min !== undefined && max !== undefined && min.atLeast > max.atMost;
}

/**
 * The fields that are set in words, in the order of the bar: `“pay”`, `checkout`, `Error`, `≥ 200 ms`, `5xx` —
 * the name in quotes, a duration as typed. The server writes them the same way in a notification
 * (`AlertTraceSearch.Words`).
 */
export function searchWords(f: TraceFilterFields): string[] {
  const parts: string[] = [];
  const name = asTheListReads(f.name), service = asTheListReads(f.service), http = f.http.trim();
  if (name) parts.push(`“${name}”`);
  if (service) parts.push(service);
  if (f.status) parts.push(STATUS_SHOWN[f.status.toLowerCase()] ?? f.status);
  const { minMs: min, maxMs: max } = f;
  if (min != null && max != null) parts.push(`${min}–${max} ms`);
  else if (min != null) parts.push(`≥ ${min} ms`);
  else if (max != null) parts.push(`≤ ${max} ms`);
  if (http) parts.push(http);
  return parts;
}

/**
 * A rule's name from the search, and so the title of its notifications:
 * `Traces: “pay”, checkout, Error, ≥ 200 ms, 5xx`.
 */
export function ruleNameFromFilters(f: TraceFilterFields): string {
  const words = searchWords(f);
  return words.length ? `Traces: ${words.join(', ')}` : 'All traces';
}

const STATUS_SHOWN: Readonly<Record<string, string>> = { error: 'Error', ok: 'OK', unset: 'Unset' };

/** The window a new rule watches, 5 minutes, in seconds. */
const DEFAULT_WINDOW_SECONDS = 300;

/** The longest window a rule's seconds can hold (an int on the server), in whole minutes. */
const LONGEST_WINDOW_SECONDS = Math.floor(2_147_483_647 / 60) * 60;

/**
 * The window for a minimum duration, in seconds: twice the minimum, up to the next whole minute, once
 * that is longer than the 5 minutes a new rule watches; null below, and past the longest window a rule
 * can have. A trace is counted by the start of its root span, which arrives once it has ended: one longer than the
 * window is never counted (А-В).
 */
export function windowForMinimum(minMs: number | null): number | null {
  if (minMs == null || !(minMs * 2 > DEFAULT_WINDOW_SECONDS * 1000)) return null;
  const seconds = Math.ceil(minMs * 2 / 60_000) * 60;
  return seconds <= LONGEST_WINDOW_SECONDS ? seconds : null;
}
