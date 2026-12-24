import { QuerySourceName } from '../../../core/models/query.model';
import { jvLiteral } from '../../../shared/components/json-viewer/json-viewer.actions';

/**
 * The text of a query as the page needs to know it: what to colour, where its clauses are, and how
 * to put one more column or condition in. The server's parser is the definition of the language and
 * the page asks it whether a query is one; nothing here refuses a text, it only finds its way in it.
 */
export type TokenKind = 'space' | 'string' | 'number' | 'keyword' | 'function' | 'name' | 'mark';

export interface Token {
  readonly kind: TokenKind;
  readonly text: string;
  readonly at: number;
}

const KEYWORDS = new Set([
  'select', 'from', 'where', 'group', 'order', 'by', 'limit', 'as', 'asc', 'desc',
  'and', 'or', 'not', 'in', 'like', 'is', 'null', 'true', 'false',
]);

export const AGGREGATES = ['count', 'sum', 'min', 'max', 'avg', 'p50', 'p90', 'p95', 'p99', 'first', 'last', 'list'] as const;

/** Spelled as the documentation spells them. */
export const FUNCTIONS = [
  ...AGGREGATES, 'fromJson', 'fromXml', 'has', 'startsWith', 'endsWith', 'contains',
  'length', 'coalesce', 'toLower', 'toUpper', 'toNumber', 'substring',
] as const;

const FUNCTION_NAMES = new Set<string>([
  ...FUNCTIONS, 'ci_startsWith', 'ci_contains', 'ci_endsWith', 'indexOf', 'lastIndexOf', 'replace', 'concat', 'typeOf',
  'elementAt', 'keys', 'values', 'round', 'now', 'dateTime', 'toIsoString', 'datePart', 'timeOfDay', 'timeSpan',
  'totalMilliseconds', 'toTimeString', 'toHexString', 'bucket', 'toJson', 'isDefined', 'arrived',
].map(f => f.toLowerCase()));

/** A string takes a backslash as an escape and a doubled quote as a quote; an open one runs to the end. */
const TOKEN = /(\s+)|('(?:[^'\\]|\\[\s\S]|'')*'?)|(\d+(?:\.\d+)?)|([@A-Za-z_\u0080-\uffff][@A-Za-z0-9_\u0080-\uffff]*)|([\s\S])/g;

export function tokenize(text: string): Token[] {
  const tokens: Token[] = [];
  for (const m of text.matchAll(TOKEN)) {
    const [whole, space, string, number, word] = m;
    const kind: TokenKind =
      space  ? 'space'  :
      string ? 'string' :
      number ? 'number' :
      !word  ? 'mark'   : 'name';
    tokens.push({ kind, text: whole, at: m.index });
  }
  // What a word is depends on what stands beside it: `Order.Amount` has no clause in it, and
  // `count` is a function only before its parenthesis.
  const solid = tokens.filter(t => t.kind !== 'space');
  let at = -1;
  let before: Token | null = null;
  return tokens.map(t => {
    if (t.kind === 'space') return t;
    const kind = t.kind === 'name' ? kindOf(t.text.toLowerCase(), before, solid[++at + 1]?.text ?? '') : (at++, t.kind);
    return before = kind === t.kind ? t : { ...t, kind };
  });
}

/** After one of these a name or a value is due, so a word that would open a clause is a property's name there. */
const WANTS_NAME = /^(?:select|where|by|and|or|not|like|as|[,(=<>!])$/;

function kindOf(word: string, before: Token | null, next: string): TokenKind {
  if (before?.text === '.' || next === '.') return 'name';
  if (next === '(' && FUNCTION_NAMES.has(word)) return 'function';
  if (!KEYWORDS.has(word)) return 'name';
  const nameDue = before !== null && before.kind !== 'name' && WANTS_NAME.test(before.text.toLowerCase());
  // A property may be called Limit or From. Where a name is due only what must follow a clause's word makes it
  // one, and then the name is still to be written: `where ⏎ limit 100`.
  switch (word) {
    case 'from':  return nameDue && !/^(?:events|stream|spans|metrics)$/i.test(next) ? 'name' : 'keyword';
    case 'limit': return /^(?:=|<|>|!|\)|,)$/.test(next) || (nameDue && !/^\d/.test(next)) ? 'name' : 'keyword';
    case 'order':
    case 'group': return /^(?:=|<|>|!|\)|,)$/.test(next) || (nameDue && !/^by$/i.test(next)) ? 'name' : 'keyword';
    case 'where': return nameDue && (before!.text !== '(' || /^(?:=|<|>|!|\)|,|where|)$/i.test(next)) ? 'name' : 'keyword';
    case 'by':
    case 'as':    return nameDue || /^(?:=|<|>|!|\)|,)$/.test(next) ? 'name' : 'keyword';
    case 'asc':
    case 'desc':  return nameDue ? 'name' : 'keyword';
    default:      return 'keyword';
  }
}

/** Where the text of a clause starts and ends, its word included; -1 for a clause that is not there. */
export interface Clauses {
  readonly select: Span | null;
  readonly from: Span | null;
  readonly where: Span | null;
  readonly groupBy: Span | null;
  readonly orderBy: Span | null;
  readonly limit: Span | null;
}

export interface Span {
  /** Of the clause's word. */
  readonly start: number;
  /** Of what follows the word. */
  readonly body: number;
  readonly end: number;
}

type ClauseName = keyof Clauses;

/** The clauses of the query itself: those of a subquery and of an aggregate's condition stand in parentheses. */
export function clausesOf(text: string): Clauses {
  const solid = tokenize(text).filter(t => t.kind !== 'space');
  const heads: { name: ClauseName; start: number; body: number }[] = [];
  let depth = 0;
  for (let i = 0; i < solid.length; i++) {
    const t = solid[i];
    if (t.text === '(' || t.text === '[') depth++;
    else if (t.text === ')' || t.text === ']') depth = Math.max(0, depth - 1);
    if (depth > 0 || t.kind !== 'keyword') continue;
    const word = t.text.toLowerCase();
    const next = solid[i + 1];
    const pair = (word === 'group' || word === 'order') && next?.text.toLowerCase() === 'by';
    const name: ClauseName | null =
      word === 'select' || word === 'from' || word === 'where' || word === 'limit' ? word :
      pair ? (word === 'group' ? 'groupBy' : 'orderBy') : null;
    if (!name || heads.some(h => h.name === name)) continue;
    const last = pair ? next : t;
    heads.push({ name, start: t.at, body: last.at + last.text.length });
  }
  const clauses: Record<ClauseName, Span | null> = { select: null, from: null, where: null, groupBy: null, orderBy: null, limit: null };
  heads.forEach((h, i) => clauses[h.name] = { start: h.start, body: h.body, end: heads[i + 1]?.start ?? text.length });
  return clauses;
}

/** What a query reads from, or a subquery: from its parenthesis to the one that closes it. */
interface Scope {
  readonly outer: Scope | null;
  /** Not so for the parenthesis of a function or of a condition. */
  readonly isQuery: boolean;
  readonly start: number;
  end: number;
  /** Null for a parenthesis that is no query, and for a query that does not say: it reads what the one around it does. */
  from: QuerySourceName[] | null;
}

const SOURCE_NAMES: ReadonlyMap<string, QuerySourceName> = new Map([['events', 'events'], ['stream', 'events'], ['spans', 'spans']]);

function scopesOf(text: string): Scope[] {
  const solid = tokenize(text).filter(t => t.kind !== 'space');
  const scopes: Scope[] = [{ outer: null, isQuery: true, start: 0, end: text.length, from: null }];
  let scope = scopes[0];
  for (let i = 0; i < solid.length; i++) {
    const t = solid[i];
    if (t.text === '(') {
      scopes.push(scope = { outer: scope, isQuery: solid[i + 1]?.text.toLowerCase() === 'select', start: t.at + 1, end: text.length, from: null });
    } else if (t.text === ')' && scope.outer) {
      scope.end = t.at;
      scope = scope.outer;
    } else if (t.kind === 'keyword' && t.text.toLowerCase() === 'from') {
      // Of the query it stands in, though a function before it is not closed yet: `select max( from spans`.
      let query = scope;
      while (!query.isQuery) query = query.outer!;
      if (query.from) continue;
      const from: QuerySourceName[] = [];
      for (let name; (name = SOURCE_NAMES.get(solid[i + 1]?.text.toLowerCase() ?? '')); i++) {
        if (!from.includes(name)) from.push(name);
        if (solid[++i + 1]?.text !== ',') break;
      }
      if (from.length) query.from = from;
    }
  }
  return scopes;
}

/** What the query reads from at a place of its text: a subquery has a source of its own. Empty where the text does not say. */
export function sourcesAt(text: string, at: number): readonly QuerySourceName[] {
  // The last to start is the innermost.
  let scope: Scope | null = scopesOf(text).filter(s => s.start <= at && at <= s.end).at(-1)!;
  while (scope && !scope.from) scope = scope.outer;
  return scope?.from ?? [];
}

/** What the query itself reads from, whose rows are the answer. */
export const sourcesOf = (text: string): readonly QuerySourceName[] => scopesOf(text)[0].from ?? [];

/** Everything the query names, its subqueries too. */
export const sourcesIn = (text: string): readonly QuerySourceName[] => scopesOf(text).flatMap(s => s.from ?? []);

/** One column of a select list. */
export interface SelectItem {
  /** Without its `as name`. */
  readonly expr: string;
  readonly alias: string | null;
}

export function selectItems(text: string): SelectItem[] {
  const { select } = clausesOf(text);
  if (!select) return [];
  const body   = text.slice(select.body, select.end);
  const items: SelectItem[] = [];
  let depth = 0;
  let from  = 0;
  const add = (to: number) => {
    const whole = body.slice(from, to).trim();
    if (!whole) return;
    items.push(named(whole));
  };
  for (const t of tokenize(body)) {
    if (t.text === '(' || t.text === '[') depth++;
    else if (t.text === ')' || t.text === ']') depth--;
    else if (t.text === ',' && depth === 0) { add(t.at); from = t.at + 1; }
  }
  add(body.length);
  return items;
}

/** An expression and the name given to it after `as`. */
function named(whole: string): SelectItem {
  const as = /^([\s\S]*\S)\s+as\s+('(?:[^'\\]|\\[\s\S]|'')*'|[^\s'()[\],]+)$/i.exec(whole);
  return as ? { expr: as[1], alias: unquote(as[2]) } : { expr: whole, alias: null };
}

function unquote(name: string): string {
  return name.startsWith("'") ? name.slice(1, -1).replace(/''/g, "'").replace(/\\([\s\S])/g, '$1') : name;
}

/** An aggregate taken apart: `first(Body where has(Url))` is first, `Body` and `has(Url)`. */
export interface AggregateCall {
  readonly name: string;
  readonly field: string;
  readonly where: string | null;
}

export function aggregateCall(expr: string): AggregateCall | null {
  const m = /^\s*([a-z]+\d*)\s*\(([\s\S]*)\)\s*$/i.exec(expr);
  if (!m || !(AGGREGATES as readonly string[]).includes(m[1].toLowerCase())) return null;
  const where = clausesOf(m[2]).where;
  return {
    name:  m[1],
    field: (where ? m[2].slice(0, where.start) : m[2]).trim(),
    where: where ? m[2].slice(where.body).trim() : null,
  };
}

/** Puts a column at the end of the select list; `select *` and a bare `from events` become a list of what matters first. */
export function addColumn(text: string, expr: string, name: string): string {
  const as      = columnName(text, name);
  const item    = as === expr ? expr : `${expr} as ${as}`;
  const { select, from } = clausesOf(text);
  if (!select) return `select @t, ${item}\n${from ? text.trim() : `from events\n${text.trim()}`}`;
  const body = text.slice(select.body, select.end);
  if (body.trim() === '*') return `${text.slice(0, select.body)} @t, ${item}${/\s*$/.exec(body)![0] || '\n'}${text.slice(select.end)}`;
  const kept = body.trimEnd();
  // On its own line where the others are, in line with the last of them.
  const line   = kept.slice(kept.lastIndexOf('\n') + 1);
  const breaks = kept.includes('\n');
  const glue   = breaks ? `,\n${/^\s*/.exec(line)![0]}` : ', ';
  return `${text.slice(0, select.body)}${kept}${glue}${item}${body.slice(kept.length) || (select.end < text.length ? ' ' : '')}${text.slice(select.end)}`;
}

/** A name for a column: the node's own where it may stand bare, made different from those that are there. */
function columnName(text: string, wanted: string): string {
  const plain = wanted.replace(/^@/, '').replace(/[^A-Za-z0-9_]+/g, '_').replace(/^_+|_+$/g, '');
  const base  = !plain || /^\d/.test(plain) || KEYWORDS.has(plain.toLowerCase()) || FUNCTION_NAMES.has(plain.toLowerCase()) ? `c_${plain}` : plain;
  const taken = new Set(selectItems(text).map(i => (i.alias ?? i.expr).toLowerCase()));
  let name = base;
  for (let n = 2; taken.has(name.toLowerCase()); n++) name = `${base}${n}`;
  return name;
}

/** Adds a condition to the query's own `where`. */
export function addCondition(text: string, condition: string): string {
  const { select, from, where, groupBy, orderBy, limit } = clausesOf(text);
  if (where) {
    const body = text.slice(where.body, where.end);
    const kept = body.trim();
    const tail = body.slice(body.trimEnd().length) || (where.end < text.length ? '\n' : '');
    return `${text.slice(0, where.body)} ${kept ? `(${kept}) and ${condition}` : condition}${tail}${text.slice(where.end)}`;
  }
  const after = [groupBy, orderBy, limit].filter(c => c !== null).map(c => c.start);
  const at    = after.length ? Math.min(...after) : text.length;
  const head  = text.slice(0, at).trimEnd();
  const rest  = text.slice(at);
  const start = select || from ? head : `from events${head ? `\n${head}` : ''}`;
  return `${start}\nwhere ${condition}${rest ? `\n${rest}` : ''}`;
}

/**
 * The rows that have a value: for a table of events a condition on them, and for a table of groups
 * the groups that have an event with it — a condition alone would take the group's other events away.
 */
export function onlyRowsWith(text: string, condition: string, within: string | null): string | null {
  const { groupBy } = clausesOf(text);
  if (!groupBy) return addCondition(text, condition);
  const written = named(text.slice(groupBy.body, groupBy.end).trim()).expr;
  // A name the select list gave comes first there, as in SQL; a condition knows none of them.
  const alias   = /^\[('(?:[^'\\]|\\[\s\S]|'')*')\]$/.exec(written);
  const key     = selectItems(text).find(i => i.alias === (alias ? unquote(alias[1]) : written))?.expr ?? written;
  // Of several keys no one condition says "the same group", and a value out of a document is no key of a subquery's.
  if (!key || /[,(]/.test(key.replace(/\['(?:[^'\\]|\\[\s\S]|'')*'\]/g, ''))) return null;
  const inner = within ? `(${within}) and ${condition}` : condition;
  return addCondition(text, `${key} in (select ${key} where ${inner})`);
}

/** The place a refusal names: `… at pos 31 …`, counted from 0 in the text that was sent. */
export function mistakeAt(message: string, text: string): { start: number; end: number } | null {
  const m = /\bpos (\d+)/.exec(message);
  if (!m) return null;
  const solid = tokenize(text).filter(t => t.kind !== 'space');
  if (solid.length === 0) return null;
  const at    = Number(m[1]);
  // At the end of the text there is nothing to mark but the last word before it.
  const token = solid.find(t => at < t.at + t.text.length) ?? solid[solid.length - 1];
  return { start: token.at, end: token.at + token.text.length };
}

/** The first query for a field seen in an event: its values, in the events that have it. */
export function queryForField(expr: string, path: string): string {
  // The last name of its path: `Items[0].Sku` is a column of Sku, `Tags[0]` one of Tags.
  const name = /[\p{L}\p{N}_-]+(?=[^\p{L}\p{N}_-]*$)/u.exec(path.replace(/(\[(\d+|%)\])+$/, ''))?.[0] ?? '';
  return `${addColumn('select @t, @service\nfrom events', expr, name)}\nwhere ${expr} is not null\nlimit 100`;
}

/** The events of one trace, for the Logs page. */
export function traceFilter(traceId: string): string {
  return `@tr = ${jvLiteral(traceId)}`;
}
