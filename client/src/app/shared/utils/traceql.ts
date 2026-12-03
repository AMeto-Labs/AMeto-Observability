/**
 * TraceQL as the Traces page writes it, for the places that hand its search to an alert rule: the
 * page's own suggestions, and its Filter mode spelled as TraceQL. Nothing here reads TraceQL — the
 * server's parser does, for the page and for a rule alike.
 */

/** The TraceQL vocabulary the Ctrl+Space autocomplete offers: intrinsics, common OTel span
 *  attributes (dotted), status/kind enum values, and the comparison/boolean operators. */
export const TRACEQL_TOKENS: readonly string[] = [
  // intrinsics
  'status', 'duration', 'name', 'service', 'kind',
  // common span / resource attributes
  '.http.status_code', '.http.request.method', '.http.route', '.http.target', '.http.url',
  '.http.response.status_code', '.rpc.method', '.rpc.service', '.db.system', '.db.statement',
  '.db.name', '.net.peer.name', '.messaging.system', '.error',
  // enum values
  'error', 'ok', 'unset',
  'server', 'client', 'producer', 'consumer', 'internal',
  // operators / duration units
  '&&', '||', '=', '!=', '>', '>=', '<', '<=', 'ms', 's',
];

/**
 * What a trace rule may split by, as TraceQL names it: the span's fields, then the common
 * attributes. Not <code>duration</code>: it is what a measure reads.
 */
export const TRACEQL_KEYS: readonly string[] = [
  'service', 'name', 'kind', 'status', ...TRACEQL_TOKENS.filter(t => t.startsWith('.')),
];

/**
 * A text as a TraceQL string: in double quotes, or in single quotes or backticks when it holds a
 * double quote — the lexer has no escapes (a backslash stays in the value), so a quote the text
 * does not hold is its only exact spelling. Null for a text that holds all three.
 */
export function tqlString(value: string): string | null {
  for (const q of ['"', "'", '`'])
    if (!value.includes(q)) return q + value + q;
  return null;
}

/** The Traces page's Filter mode, field by field, as its bar holds them. */
export interface TraceFilterFields {
  service: string;
  /** Matched by the bar as a part of the span's name, in any case. */
  name: string;
  /** 'Ok' or 'Error'; '' for any. */
  status: string;
  minMs: number | null;
  maxMs: number | null;
  /** A code ('500') or a class ('5xx'); '' for any. */
  http: string;
}

/** A Filter mode search spelled as TraceQL, and what of it TraceQL cannot say exactly. */
export interface TraceQLFromFilters {
  query: string;
  /**
   * The bar's name, which it matches as a PART of a span's name in any case; TraceQL compares a
   * name exactly — the editor marks it to check. Null when the bar had none.
   */
  inexactName: string | null;
}

/**
 * The Filter mode's search as TraceQL, field by field in the bar's order, as the server matches
 * each one (<code>SpanReader.Matches</code>): the service and the status as they are, the
 * durations inclusive, an HTTP class as the range of codes it stands for. The name goes over as
 * <code>name = "…"</code> and is returned in <code>inexactName</code>. '' when no field is set.
 */
export function traceqlFromFilters(f: TraceFilterFields): TraceQLFromFilters {
  const parts: string[] = [];
  let inexactName: string | null = null;

  const service = f.service.trim();
  const svc = service ? tqlString(service) : null;
  if (svc) parts.push(`service = ${svc}`);
  if (f.status) parts.push(`status = ${f.status.toLowerCase()}`);
  const name = f.name.trim();
  const quoted = name ? tqlString(name) : null;
  if (quoted) { parts.push(`name = ${quoted}`); inexactName = name; }
  if (f.minMs != null) parts.push(`duration >= ${f.minMs}ms`);
  if (f.maxMs != null) parts.push(`duration <= ${f.maxMs}ms`);
  const http = f.http.trim();
  const cls = /^([1-5])xx$/i.exec(http);
  if (cls) parts.push(`.http.status_code >= ${cls[1]}00 && .http.status_code < ${+cls[1] + 1}00`);
  else if (/^\d+$/.test(http)) parts.push(`.http.status_code = ${http}`);

  return { query: parts.length ? `{ ${parts.join(' && ')} }` : '', inexactName };
}
