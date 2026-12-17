/**
 * TraceQL as the Traces page writes it, for the places that hand its search to an alert rule: the
 * page's own suggestions, and its Filter mode spelled as TraceQL. Nothing here reads TraceQL — the
 * server's parser does, for the page and for a rule alike.
 */

/**
 * The TraceQL vocabulary the Ctrl+Space autocomplete offers: intrinsics and the root test, common
 * OTel span attributes (dotted), status/kind enum values, and the comparison/boolean operators —
 * the regular-expression pair among them. The popup completes the word under the caret and shows
 * the first 40 candidates; an operator is no word, so it is offered only with nothing typed, as
 * one of the first 40 — keep the list within them.
 */
export const TRACEQL_TOKENS: readonly string[] = [
  // intrinsics; `nestedSetParent < 0` is the root test
  'status', 'duration', 'name', 'service', 'kind', 'nestedSetParent',
  // common span / resource attributes
  '.http.status_code', '.http.request.method', '.http.route', '.http.target', '.http.url',
  '.http.response.status_code', '.rpc.method', '.rpc.service', '.db.system', '.db.statement',
  '.db.name', '.net.peer.name', '.messaging.system', '.error',
  // enum values
  'error', 'ok', 'unset',
  'server', 'client', 'producer', 'consumer', 'internal',
  // operators / duration units
  '&&', '||', '=', '!=', '=~', '!~', '>', '>=', '<', '<=', 'ms', 's',
];

/**
 * What a trace rule may split by, as TraceQL names it: the span's fields, then the common
 * attributes. Not <code>duration</code>: it is what a measure reads.
 */
export const TRACEQL_KEYS: readonly string[] = [
  'service', 'name', 'kind', 'status', ...TRACEQL_TOKENS.filter(t => t.startsWith('.')),
];

/**
 * A text as a TraceQL string, in the first of double quotes, single quotes and backticks that holds
 * it exactly. The lexer keeps a backslash and the character after it as they are written — the pair
 * is in the value — and ends the string at the first quote of its kind that is not such a character.
 * So a quote holds a text none of whose quotes of that kind stands on its own — each is the
 * character after a backslash — and that does not end in an odd run of backslashes: the last one
 * would take the closing quote for its own, and the string would never close. Null for a text no
 * quote holds.
 */
export function tqlString(value: string): string | null {
  for (const q of ['"', "'", '`'])
    if (holds(q, value)) return q + value + q;
  return null;
}

/** Whether the lexer, reading <code>value</code> after an opening <code>q</code>, reaches its end before a closing one. */
function holds(q: string, value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    if (value[i] === '\\') { if (++i === value.length) return false; }
    else if (value[i] === q) return false;
  }
  return true;
}

/** A span name as a TraceQL condition — <code>name = "…"</code>, its quotes as tqlString picks them. Null for a name no quote can hold. */
export function nameCondition(name: string): string | null {
  const quoted = tqlString(name);
  return quoted ? `name = ${quoted}` : null;
}

/** The Traces page's Filter mode, field by field, as its bar holds them. */
export interface TraceFilterFields {
  service: string;
  /** Matched by the bar as a part of the span's name, in any case. */
  name: string;
  /** 'Ok' or 'Error'; '' for any. */
  status: string;
  /**
   * As the bar holds them, in milliseconds, both ends included. The search applies any bound it is
   * sent — 0 and a part of a millisecond as well — and refuses a negative one (D7).
   */
  minMs: number | null;
  maxMs: number | null;
  /** A code ('500') or a class ('5xx'); '' for any. */
  http: string;
}

/** A Filter mode search spelled as TraceQL, and what of it TraceQL cannot say exactly. */
export interface TraceQLFromFilters {
  query: string;
  /**
   * The bar's name, which it matches as a PART of a span's name; TraceQL compares the whole name —
   * both in any case. The editor marks it to check. Null when the bar had none.
   */
  inexactName: string | null;
  /**
   * The fields the search had that the query leaves out, so that it is wider than the search by
   * them: a service or a name no quote can hold, a duration bound this spelling does not carry
   * yet — <code>'min'</code>, <code>'max'</code>; see traceqlFromFilters — and an HTTP status off the
   * page's address that is neither a code nor a class, <code>'http'</code>.
   */
  dropped: ('service' | 'name' | 'min' | 'max' | 'http')[];
}

/**
 * The Filter mode's fields as TraceQL, in the bar's order: the service and the status as they are,
 * the durations inclusive, an HTTP class as the range of codes it stands for, the name as
 * <code>name = "…"</code> — returned in <code>inexactName</code>. '' when no field is set.
 *
 * <p>A duration bound goes over as a whole number of milliseconds above 0, and a minimum of 0 is
 * left out: it bounds nothing. TEMPORARY, until the alerts' hand-over spells a duration of any
 * kind: the search applies "at most 0" and a part of a millisecond as well (D7), and refuses a
 * negative bound, and this spelling writes none of them — each is left out of the query, which is
 * then wider than the search, and named in <code>dropped</code>, for the editor to say so.</p>
 *
 * <p>Each field in TraceQL's words — not the page's set. The page lists TRACES: by their root
 * span's name, duration and HTTP code, and by a service or an error on any of their spans. The
 * query matches SPANS, each of which meets every condition on its own; the editor says so.</p>
 */
export function traceqlFromFilters(f: TraceFilterFields): TraceQLFromFilters {
  const parts: string[] = [];
  const dropped: TraceQLFromFilters['dropped'] = [];
  let inexactName: string | null = null;

  const service = f.service.trim();
  if (service) {
    const svc = tqlString(service);
    if (svc) parts.push(`service = ${svc}`); else dropped.push('service');
  }
  if (f.status) parts.push(`status = ${f.status.toLowerCase()}`);
  const name = f.name.trim();
  if (name) {
    const condition = nameCondition(name);
    if (condition) { parts.push(condition); inexactName = name; } else dropped.push('name');
  }
  // A bound as a condition, or left out — and named but for a minimum of 0 (TEMPORARY, see above).
  const bound = (ms: number | null, end: 'min' | 'max', op: '>=' | '<=') => {
    if (ms == null || (end === 'min' && ms === 0)) return;
    if (Number.isInteger(ms) && ms > 0) parts.push(`duration ${op} ${ms}ms`);
    else dropped.push(end);
  };
  bound(f.minMs, 'min', '>=');
  bound(f.maxMs, 'max', '<=');
  const http = f.http.trim();
  const cls = /^([1-5])xx$/i.exec(http);
  if (cls) parts.push(`.http.status_code >= ${cls[1]}00 && .http.status_code < ${+cls[1] + 1}00`);
  else if (/^\d+$/.test(http)) parts.push(`.http.status_code = ${http}`);
  else if (http) dropped.push('http');

  return { query: parts.length ? `{ ${parts.join(' && ')} }` : '', inexactName, dropped };
}
