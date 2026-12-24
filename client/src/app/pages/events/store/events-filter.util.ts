import { LEVELS, Level, levelShort } from '../../../core/models/event.model';
import { type TimePreset, QUICK_RANGE_LABELS } from '../../../shared/utils/time-range';

/** The levels in the order every picker and chip strip lists them, each with its badge. */
export const LEVEL_ITEMS: readonly { key: Level; short: string }[] =
  LEVELS.map(key => ({ key, short: levelShort(key) }));

/**
 * The time range — its presets, bounds, formats and labels — lives in shared/utils/time-range,
 * which the Statistics page shares; re-exported here so the Logs page's imports read as they did.
 */
export {
  type TimePreset, type QuickRange, DEFAULT_PRESET, fmtDateInput, endOfMinuteIso, parseCustomDate,
  presetRange, fmtSpan, fmtPoint, customRangeLabel, utcOffsetLabel,
} from '../../../shared/utils/time-range';

/** The quick ranges the Logs page offers — the first three of the shared six. */
export type LogsQuickRange = '1d' | '3d' | '7d';
export const LOGS_QUICK_RANGES: readonly LogsQuickRange[] = ['1d', '3d', '7d'];

/** The time range dropdown's quick ranges, in the order it lists them. */
export const PRESET_LABELS: Readonly<Record<LogsQuickRange, string>> = {
  '1d': QUICK_RANGE_LABELS['1d'],
  '3d': QUICK_RANGE_LABELS['3d'],
  '7d': QUICK_RANGE_LABELS['7d'],
};

/** Presets that saved links still carry, read as the one that replaced each. */
const LEGACY_PRESETS: Readonly<Record<string, TimePreset>> = { '24h': '1d' };

/** A `preset=` URL value as a preset, or null when it names none. */
export function parsePreset(raw: string | null): TimePreset | null {
  if (raw === null) return null;
  if (raw === 'custom') return 'custom';
  // Own keys only: `in` would accept `preset=toString`.
  if (Object.hasOwn(LEGACY_PRESETS, raw)) return LEGACY_PRESETS[raw];
  return Object.hasOwn(PRESET_LABELS, raw) ? raw as TimePreset : null;
}

/** Safe identifier as accepted by the server-side lexer (letter/digit/_/@). */
const IDENT_RE = /^[A-Za-z_@][A-Za-z0-9_@]*$/;

/** The trailing token under the caret that the autocomplete popup completes — kept in shared/utils, which the shared filter field reads. */
export { PREFIX_RE, currentPrefix } from '../../../shared/utils/filter-prefix';

/** Matches an `@l = …` / `@l <> …` / `@l in […]` / `@l not in […]` clause for splicing. */
const LEVEL_CLAUSE_RE =
  /@l\s+not\s+in\s*\[[^\]]*\]|@l\s+in\s*\[[^\]]*\]|@l\s*(?:<>|!=|=)\s*'[^']*'/gi;

// ── The services picker's clause ────────────────────────────────────────────
//
// The picker owns ONE clause: a top-level AND conjunct `@service = '…'` / `@service in […]` —
// under any name the server answers for the field. Only such a conjunct is a SELECTION: it
// constrains every row. The same text under a `not`, or beside a top-level `or`, does not, and
// reading it as one hid rows the server had rightly returned. The field names are matched
// ORDINALLY, as the server matches its aliases (`@SERVICE` is a user property there); the `in`
// keyword, like every keyword, in any case.

/** PropertyPath.Separator: what the server's parser joins a property path's segments with. */
const PATH_SEP = '\u0001';

/**
 * The KEYS the server resolves to the field (BuiltinFields, the ServiceName row): `@service`;
 * `ServiceName`; `service.name` as one key, which only a bracket writes (`['service.name']`, the
 * spelling the picker wrote before `@service` — saved searches, history and shared URLs still
 * carry it); and the path `service`/`name`, which bare `service.name` becomes, and
 * `service['name']`, `['service'].name` and `['service']['name']` too.
 *
 * The picker used to match SPELLINGS, with a regex, and every spelling it missed kept its clause
 * as the user's own text while a pick ANDed `@service = 'new'` in front of it: two service
 * clauses that contradict, and an empty page. So a conjunct is now read the way the server reads
 * it ({@link lex}, {@link readPath}) and the KEY that comes out is what is compared — ordinally,
 * as the server compares it, so `service.namespace`, `servicename` and `service['name']['x']`
 * stay properties here as they are there.
 */
const SERVICE_KEYS: ReadonlySet<string> =
  new Set(['@service', 'ServiceName', 'service.name', `service${PATH_SEP}name`]);

/** A token of the server's filter lexer, as far as the picker's clause needs one. */
interface Token {
  kind: 'ident' | 'string' | 'number' | 'punct' | 'op';
  /** An identifier as written; a string's value, its escapes undone; otherwise the symbol. */
  text: string;
  /** Where the token starts, and ends, in the source: a conjunct is cut out of it verbatim. */
  start: number;
  end: number;
}

/** `char.IsLetter` / `char.IsDigit`, the lexer's tests — one UTF-16 unit at a time, as there. */
const isLetter = (ch: string) => /\p{L}/u.test(ch);
const isDigit = (ch: string | undefined) => ch !== undefined && /\p{Nd}/u.test(ch);
const isIdentPart = (ch: string) =>
  ch === '@' || ch === '_' || ch === '.' || isLetter(ch) || isDigit(ch);

const isPunct = (t: Token | undefined, ch: string) => t?.kind === 'punct' && t.text === ch;

/**
 * `src` in the server lexer's tokens (Lexer.Tokenise), rule for rule: whitespace separates
 * tokens; `'…'` is a string in which `\x` is x and `''` is a quote; `( ) [ ] ,` stand alone; a
 * `.` not before a digit is a dot; `= != <> < <= > >=` are operators; a number starts with `-`,
 * a digit or `.digit`; an identifier starts with `@`, `_` or a letter and runs on through those,
 * digits AND DOTS; any other character is skipped, as the lexer skips it. A string still open at
 * the end is read to the end, as the lexer reads it, and `open` says so.
 */
function lex(src: string): { tokens: Token[]; open: boolean } {
  const tokens: Token[] = [];
  const add = (kind: Token['kind'], text: string, start: number, end: number) =>
    tokens.push({ kind, text, start, end });
  let i = 0;
  while (i < src.length) {
    const start = i;
    const c = src[i];
    const two = src.slice(i, i + 2);
    if (/\s/.test(c)) {
      i++;
    } else if (c === "'") {
      let text = '';
      for (i++; ; ) {
        if (i >= src.length) {
          add('string', text, start, i);
          return { tokens, open: true };
        }
        if (src[i] === '\\' && i + 1 < src.length) { text += src[i + 1]; i += 2; }
        else if (src[i] === "'" && src[i + 1] === "'") { text += "'"; i += 2; }
        else if (src[i] === "'") { i++; break; }
        else { text += src[i]; i++; }
      }
      add('string', text, start, i);
    } else if ('()[],'.includes(c) || (c === '.' && !isDigit(src[i + 1]))) {
      i++;
      add('punct', c, start, i);
    } else if (two === '!=' || two === '<=' || two === '<>' || two === '>=') {
      i += 2;
      add('op', two, start, i);
    } else if (c === '=' || c === '<' || c === '>') {
      i++;
      add('op', c, start, i);
    } else if (c === '-' || c === '.' || isDigit(c)) {        // a `.` here has a digit after it
      if (c === '-') i++;
      while (i < src.length && (src[i] === '.' || isDigit(src[i]))) i++;
      add('number', src.slice(start, i), start, i);
    } else if (c === '@' || c === '_' || isLetter(c)) {
      i++;
      while (i < src.length && isIdentPart(src[i])) i++;
      add('ident', src.slice(start, i), start, i);
    } else {
      i++;
    }
  }
  return { tokens, open: false };
}

/**
 * The key the server's parser makes of the property path starting at `t[p]`
 * (FilterParser.ReadPropertyPath) — an identifier split at its dots, a bracketed string kept whole
 * as one segment, then any run of `.identifier` and `['segment']`, all joined with U+0001 — and
 * the position after it; null when no path starts there. A bracketed number, an array index, is
 * not read: no key of the field has one, so a clause holding one is not the picker's.
 */
function readPath(t: readonly Token[], p: number): { key: string; end: number } | null {
  const bracketed = (k: number): string | null =>
    isPunct(t[k], '[') && t[k + 1]?.kind === 'string' && isPunct(t[k + 2], ']')
      ? t[k + 1].text
      : null;

  const segs: string[] = [];
  const first = bracketed(p);
  if (first !== null) { segs.push(first); p += 3; }
  else if (t[p]?.kind === 'ident') { segs.push(...t[p].text.split('.')); p++; }
  else return null;

  for (;;) {
    const seg = bracketed(p);
    if (seg !== null) {
      segs.push(seg);
      p += 3;
    } else if (isPunct(t[p], '.') && t[p + 1]?.kind === 'ident') {
      segs.push(...t[p + 1].text.split('.'));
      p += 2;
    } else {
      return { key: segs.join(PATH_SEP), end: p };
    }
  }
}

/**
 * `t` without the parentheses around ALL of it: the parser reads `( expr )` as expr (ParseAtom).
 * One pass: each `(` is matched to its `)` once, then pairs are peeled while the first token's
 * match is the last — `(a) and (b)` is not one pair. It used to peel one pair at a time and scan
 * the whole conjunct again for each, which costs depth × length, on every keystroke of a draft
 * (#118 ultrareview).
 */
function unwrapped(t: Token[]): Token[] {
  const closer = new Map<number, number>();
  const open: number[] = [];
  for (let k = 0; k < t.length; k++) {
    if (isPunct(t[k], '(')) open.push(k);
    else if (isPunct(t[k], ')') && open.length > 0) closer.set(open.pop()!, k);
  }
  let lo = 0;
  let hi = t.length - 1;
  while (lo < hi && closer.get(lo) === hi) { lo++; hi--; }
  return t.slice(lo, hi + 1);
}

/**
 * The services a conjunct SELECTS — `field = 'x'` or `field in ['x', …]`, `field` being any
 * spelling the server resolves to the built-in service, inside any parentheses, and `'x' = field`
 * too: the parser moves a literal on the left to the right. Null for anything else: an exclusion
 * (`<>`, `not in`), another property, a comparison with something that is not a name, a list
 * holding one, text after the clause, or an `or` of service tests. A name is never empty, and a
 * string still open — a draft being typed, `@service = 'pay` — reads as nothing, where the lexer
 * would read it to the end.
 */
function serviceSelection(conjunct: string): string[] | null {
  const lexed = lex(conjunct);
  if (lexed.open) return null;
  const t = unwrapped(lexed.tokens);
  const isName = (k: number) => t[k]?.kind === 'string' && t[k].text.length > 0;
  const isEq = (k: number) => t[k]?.kind === 'op' && t[k].text === '=';

  if (isName(0) && isEq(1)) {
    const right = readPath(t, 2);
    return right && right.end === t.length && SERVICE_KEYS.has(right.key) ? [t[0].text] : null;
  }

  const path = readPath(t, 0);
  if (!path || !SERVICE_KEYS.has(path.key)) return null;
  let p = path.end;
  if (isEq(p)) return isName(p + 1) && p + 2 === t.length ? [t[p + 1].text] : null;

  if (t[p]?.kind !== 'ident' || t[p].text.toLowerCase() !== 'in' || !isPunct(t[p + 1], '['))
    return null;
  const names: string[] = [];
  for (p += 2; isName(p); ) {
    names.push(t[p++].text);
    if (!isPunct(t[p], ',')) break;
    p++;                                                      // the parser takes a trailing comma
  }
  return names.length > 0 && isPunct(t[p], ']') && p + 1 === t.length ? names : null;
}

/** The picker's oldest clause, `(service.name = 'x' or ApplicationContext = 'x')`: replaced, never read. */
const LEGACY_SERVICE_OR_CLAUSE =
  /^\(service\.name\s*=\s*'[^']*'\s*or\s*ApplicationContext\s*=\s*'[^']*'\)$/;

/**
 * The top-level AND conjuncts of `expr` — cut at each `and` outside parentheses and brackets, as
 * written — or null when `expr` has a top-level `or`, where no single conjunct constrains every
 * row.
 *
 * Cut at the lexer's TOKENS, not at whitespace. The lexer needs none around a connective: a
 * string ends at its quote, a number at its last digit, and `(`, `)`, `[`, `]` are tokens of their
 * own, so `'eu'or`, `)or(`, `]or` and `1or` hold an `or`, and `'old'and` an `and`. A splitter that
 * wanted spaces read `@service = 'x' and A = 'eu'or B = 'us'` as two conjuncts — and since `and`
 * binds tighter than `or`, it took a service test in one branch of the `or` for a selection of
 * every row, which a pick then rewrote (#118 review F1). A string still open reads to the end
 * here, as there.
 */
function topLevelConjuncts(expr: string): string[] | null {
  const parts: string[] = [];
  let depth = 0;
  let from = 0;
  for (const tok of lex(expr).tokens) {
    if (isPunct(tok, '(') || isPunct(tok, '[')) depth++;
    else if (isPunct(tok, ')') || isPunct(tok, ']')) depth--;
    else if (depth === 0 && tok.kind === 'ident') {
      const word = tok.text.toLowerCase();
      if (word === 'or') return null;
      if (word === 'and') {
        parts.push(expr.slice(from, tok.start).trim());
        from = tok.end;
      }
    }
  }
  parts.push(expr.slice(from).trim());
  return parts.filter(p => p.length > 0);
}

/**
 * True for a conjunct that selects services, under any name of the field, or for the picker's
 * oldest clause.
 */
function isServiceClause(conjunct: string): boolean {
  return serviceSelection(conjunct) !== null || LEGACY_SERVICE_OR_CLAUSE.test(conjunct);
}

/**
 * `from events where ` at the front of a filter, and the filter after it. The server reads the two
 * as one filter, so the text stays as the user typed it; a clause the page adds goes AFTER the
 * `where`, as in front of it the whole would be read as neither.
 */
function splitSource(expr: string): [source: string, filter: string] {
  const source = /^\s*from\s+(?:events|stream)\s+where\s+(?=\S)/i.exec(expr)?.[0] ?? '';
  return [source, expr.slice(source.length)];
}

/** A filter the page made, behind the source its text began with — which needs a condition to stand. */
const withSource = (source: string, filter: string) => (filter.trim() ? source + filter : '');

/**
 * `expr` with the inside of every `in (select …)` taken out, and the function that puts them back.
 * What a subquery asks is asked of other events than the ones shown: `@tr in (select @tr where
 * @l = 'Error')` is every event of the traces that had an error, and read as a selection of the
 * Error level it would hide all but the errors.
 */
function withoutSubqueries(expr: string): { text: string; restore: (text: string) => string } {
  const { tokens } = lex(expr);
  const isWord = (t: Token | undefined, word: string) => t?.kind === 'ident' && t.text.toLowerCase() === word;
  const taken: string[] = [];
  let text = '';
  let from = 0;
  for (let i = 0; i < tokens.length; i++) {
    if (!isWord(tokens[i], 'in') || !isPunct(tokens[i + 1], '(') || !isWord(tokens[i + 2], 'select')) continue;
    const start = tokens[i + 1].end;
    let depth = 1;
    for (i += 2; i < tokens.length; i++) {
      if (isPunct(tokens[i], '(')) depth++;
      else if (isPunct(tokens[i], ')') && --depth === 0) break;
    }
    const end = i < tokens.length ? tokens[i].start : expr.length;   // one not closed yet runs to the end
    text += `${expr.slice(from, start)}\u0002${taken.length}\u0002`;
    taken.push(expr.slice(start, end));
    from = end;
  }
  text += expr.slice(from);
  return { text, restore: t => t.replace(/\u0002(\d+)\u0002/g, (_, n: string) => taken[+n]) };
}

/** Milliseconds between .NET DateTime min (0001-01-01 UTC) and Unix epoch (1970-01-01 UTC). */
const DOTNET_TICKS_UNIX_EPOCH_MS = 62_135_596_800_000;

/** Built-in tokens always offered by the filter autocomplete popup. */
export const BUILTIN_SUGGESTIONS = [
  '@l', '@mt', '@t', '@x', '@x.Type', '@x.Message', '@x.StackTrace',
  '@i', '@r', '@sp', '@tr', '@service',
  'and', 'or', 'not', 'in', 'like',
  'true', 'false', 'null',
  'has(', 'isDefined(', 'startsWith(', 'contains(', 'endsWith(',
  'ci_startsWith(', 'ci_contains(',
  'length(', 'coalesce(', 'fromJson(', 'toJson(',
  'toLower(', 'toUpper(', 'toNumber(',
  'substring(', 'indexOf(', 'lastIndexOf(', 'replace(', 'concat(',
  'ci_endsWith(', 'typeOf(', 'elementAt(', 'keys(', 'values(',
  'round(', 'now(', 'dateTime(', 'toIsoString(',
  'datePart(', 'timeOfDay(', 'timeSpan(', 'totalMilliseconds(',
  'toTimeString(', 'toHexString(', 'bucket(', 'offsetIn(', 'arrived(',
  'fromXml(', 'fromBase64(', 'toBase64(', 'regexMatch(', 'regexExtract(',
];

const ALL_LEVELS = () => new Set(LEVELS as readonly string[]);

/**
 * Walks a property bag and yields every reachable path in filter-language form
 * (`Foo.Bar`, `Foo['weird-key']`, `Tags[0]`). Arrays are traversed but only the
 * first element contributes suggestions — the goal is to expose shape, not values.
 */
export function collectPropPaths(obj: unknown, prefix: string, out: Set<string>, depth: number): void {
  if (depth > 4 || obj === null || obj === undefined) return;
  if (Array.isArray(obj)) {
    if (prefix) out.add(prefix);
    if (obj.length > 0) collectPropPaths(obj[0], `${prefix}[0]`, out, depth + 1);
    return;
  }
  if (typeof obj !== 'object') return;
  for (const [k, v] of Object.entries(obj as Record<string, unknown>)) {
    const seg = IDENT_RE.test(k) ? (prefix ? `${prefix}.${k}` : k) : `${prefix}['${k.replace(/'/g, "\\'")}']`;
    out.add(seg);
    collectPropPaths(v, seg, out, depth + 1);
  }
}

/** Converts JS milliseconds-since-Unix-epoch into .NET UTC ticks (100ns since 0001-01-01). */
export function msToDotNetUtcTicks(ms: number): number {
  return (ms + DOTNET_TICKS_UNIX_EPOCH_MS) * 10_000;
}

/**
 * Converts an ISO-8601 timestamp into .NET UTC ticks (100 ns since 0001-01-01) as a
 * decimal string, preserving the full 7-digit fractional second.
 *
 * `new Date(iso).getTime()` floors to milliseconds, and the server's keyset cursor
 * compares the timestamp strictly first — so every event whose ticks fell between the
 * floored cursor and the boundary event's true ticks was silently skipped at each
 * infinite-scroll page boundary (at high ingest rates that is dozens of events per
 * millisecond). Ticks also exceed Number.MAX_SAFE_INTEGER (6.4e17 > 2^53), so the math
 * runs in BigInt and the result travels as a string.
 */
export function isoToDotNetUtcTicksString(iso: string): string {
  const m = /^(\d{4}-\d{2}-\d{2}[Tt ]\d{2}:\d{2}:\d{2})(?:\.(\d+))?(.*)$/.exec(iso);
  if (m) {
    const baseMs = Date.parse(m[1] + m[3]); // seconds-precision part keeps its own tz suffix
    if (!Number.isNaN(baseMs)) {
      const fracTicks = (m[2] ?? '').padEnd(7, '0').slice(0, 7);
      return ((BigInt(baseMs) + BigInt(DOTNET_TICKS_UNIX_EPOCH_MS)) * 10_000n + BigInt(fracTicks)).toString();
    }
  }
  // Unrecognised shape — fall back to millisecond precision rather than fail the query.
  return String(msToDotNetUtcTicks(new Date(iso).getTime()));
}

/**
 * Removes all matches of `pattern` from a filter expression, then cleans up
 * dangling `and`/`or` connectives and extra whitespace — used to splice out a
 * previous clause before inserting a new one, without erasing the user's own text.
 */
export function stripFilterClause(expr: string, pattern: RegExp): string {
  let out = expr
    .replace(pattern, '')
    // Two connectives left facing each other where the clause used to be. Only `and and`
    // was collapsed, so a query joined with `or` — or with a mix — left `or  or` behind,
    // which the server now refuses outright instead of quietly mis-reading. The user never
    // typed the broken string: a checkbox click built it.
    .replace(/\s+(?:and|or)(?:\s+(?:and|or))+\s+/gi, (m) => (/\bor\b/i.test(m) ? ' or ' : ' and '));

  // Until it settles. One pass was not enough: stripping the level clause out of
  // `not @l = 'Error' and X` leaves `not  and X`, where the collapse above does not fire — it
  // wants two connectives side by side — so removing the leading `not` left `and X`, a filter
  // opening with a dangling connective, patched straight in and sent. A checkbox click built
  // that string; the user never typed it.
  let previous: string;
  do {
    previous = out;
    out = out
      .replace(/^\s*(?:and|or|not)\s+/i, '')
      .replace(/\s+(?:and|or|not)\s*$/i, '')
      .trim();
  } while (out !== previous);

  return out;
}

/** Active log levels in a filter expression. Full set when there's no `@l` clause. */
export function parseLevelsFromFilter(filter: string): Set<string> {
  const expr = withoutSubqueries(filter).text;
  // `@l not in ['A', 'B']` ⇒ every level except the listed ones.
  const notInMatch = expr.match(/@l\s+not\s+in\s*\[([^\]]+)\]/i);
  if (notInMatch) {
    const levels = ALL_LEVELS();
    for (const m of notInMatch[1].matchAll(/'([^']+)'/g)) levels.delete(m[1]);
    return levels;
  }
  const inMatch = expr.match(/@l\s+in\s*\[([^\]]+)\]/i);
  if (inMatch) {
    const levels = new Set<string>();
    for (const m of inMatch[1].matchAll(/'([^']+)'/g)) levels.add(m[1]);
    return levels.size > 0 ? levels : ALL_LEVELS();
  }
  // `@l <> 'A'` / `@l != 'A'` ⇒ every level except A.
  const neqMatch = expr.match(/@l\s*(?:<>|!=)\s*'([^']+)'/i);
  if (neqMatch) {
    const levels = ALL_LEVELS();
    levels.delete(neqMatch[1]);
    return levels;
  }
  const eqMatch = expr.match(/@l\s*=\s*'([^']+)'/i);
  if (eqMatch) return new Set([eqMatch[1]]);
  return ALL_LEVELS();
}

/**
 * The services the filter SELECTS: those named by the picker's clause when it is a top-level AND
 * conjunct (any spelling of the field). Empty — "all services" — when there is none, including
 * when the clause sits under a `not` or beside a top-level `or`, where it selects nothing.
 */
export function parseServicesFromFilter(expr: string): Set<string> {
  for (const conjunct of topLevelConjuncts(splitSource(expr)[1]) ?? []) {
    const names = serviceSelection(conjunct);
    if (names) return new Set(names);
  }
  return new Set<string>();
}

/** Rewrites the `@l` clause of `expr` for the given active `levels` (empty clause = all levels). */
export function setLevelsClause(expr: string, levels: Set<string>): string {
  const [source, filter] = splitSource(expr);
  const { text, restore } = withoutSubqueries(filter);
  const stripped = restore(stripFilterClause(text, LEVEL_CLAUSE_RE));
  if (levels.size === LEVELS.length) return withSource(source, stripped);
  let clause: string;
  if (levels.size === 1) {
    clause = `@l = '${[...levels][0]}'`;
  } else if (levels.size === LEVELS.length - 1) {
    const excluded = (LEVELS as readonly string[]).find((l) => !levels.has(l))!;
    clause = `@l <> '${excluded}'`;
  } else {
    clause = `@l in [${[...levels].map((l) => `'${l}'`).join(', ')}]`;
  }
  return withSource(source, stripped.trim() ? `${clause} and ${stripped.trim()}` : clause);
}

/** A filter with its level picks set aside — see {@link splitLevels}. */
export interface LevelSplit {
  /** The filter without the conjuncts that were set aside; '' when it held nothing else. */
  rest: string;
  /** The levels those conjuncts admit between them, as LEVELS spells them; null when none was set aside. */
  levels: string[] | null;
}

/**
 * The levels one conjunct admits when it is a plain test of `@l` against level names —
 * `@l = 'Error'`, `@l <> 'Debug'`, `@l in ['Error', 'Fatal']`, `@l not in […]`, inside any
 * parentheses — or null for anything else. The names are the server's six, in any case: it
 * compares them without case and knows no alias in a comparison (`@l = 'Info'` matches nothing),
 * so a clause naming anything else is left for the server to read.
 */
function plainLevelTest(conjunct: string): Set<string> | null {
  const lexed = lex(conjunct);
  if (lexed.open) return null;
  const t = unwrapped(lexed.tokens);
  if (t[0]?.kind !== 'ident' || t[0].text !== '@l') return null;

  const canonical = (k: number): string | null =>
    t[k]?.kind === 'string'
      ? (LEVELS as readonly string[]).find(l => l.toLowerCase() === t[k].text.toLowerCase()) ?? null
      : null;
  const except = (names: Set<string>) => new Set((LEVELS as readonly string[]).filter(l => !names.has(l)));

  if (t[1]?.kind === 'op' && (t[1].text === '=' || t[1].text === '<>' || t[1].text === '!=')) {
    const name = canonical(2);
    if (name === null || t.length !== 3) return null;
    return t[1].text === '=' ? new Set([name]) : except(new Set([name]));
  }

  let p = 1;
  const word = (k: number, w: string) => t[k]?.kind === 'ident' && t[k].text.toLowerCase() === w;
  const negated = word(p, 'not');
  if (negated) p++;
  if (!word(p, 'in') || !isPunct(t[p + 1], '[')) return null;
  const names = new Set<string>();
  for (p += 2; ; ) {
    const name = canonical(p);
    if (name === null) break;
    names.add(name);
    p++;
    if (!isPunct(t[p], ',')) break;
    p++;                                                      // the parser takes a trailing comma
  }
  if (names.size === 0 || !isPunct(t[p], ']') || p + 1 !== t.length) return null;
  return negated ? except(names) : names;
}

/**
 * Sets a filter's level picks aside: its top-level AND conjuncts that are plain tests of `@l`
 * ({@link plainLevelTest}) are taken out, and the levels they admit between them are returned
 * beside what is left. What is left is still the user's filter, word for word, and still tests
 * whatever else it tested — a level under a `not` or in an `or`, the `Level` spelling, a bare
 * level name — so asking the server for `rest` and keeping the series of `levels` is the same
 * question as the whole filter, asked in a way that also answers it for every other level.
 *
 * <p>A filter with a top-level `or` has no conjunct that constrains every row, and one with no
 * plain level test has nothing to set aside: both come back whole, with `levels` null.</p>
 */
export function splitLevels(expr: string): LevelSplit {
  const conjuncts = topLevelConjuncts(expr);
  if (conjuncts === null) return { rest: expr.trim(), levels: null };

  const tests: Set<string>[] = [];
  const kept: string[] = [];
  for (const conjunct of conjuncts) {
    const admits = plainLevelTest(conjunct);
    if (admits === null) kept.push(conjunct); else tests.push(admits);
  }
  if (tests.length === 0) return { rest: expr.trim(), levels: null };
  // Two picks are both conditions: what they admit between them is what every one of them does.
  return {
    rest: kept.join(' and '),
    levels: (LEVELS as readonly string[]).filter(l => tests.every(t => t.has(l))),
  };
}

/**
 * `s` as a string literal the server's lexer reads back as `s`. It ends a string at a lone quote
 * and takes a backslash as an escape of the character after it, so `'O'Brien'` was the name `O`
 * followed by text it could not use, and `'DOMAIN\svc'` the name `DOMAINsvc`. The quote is
 * doubled, as `jvLiteral` writes it; the backslash is escaped.
 */
export function quoted(s: string): string {
  return `'${s.replace(/\\/g, '\\\\').replace(/'/g, "''")}'`;
}

/** "Find all like this": the events on this message template, in place of the current filter. */
export function findLikeFilter(mt: string | undefined): string {
  return `@mt = ${quoted(mt ?? '')}`;
}

/**
 * "Exclude these": the current filter without this template — `(current) and @mt <> '…'` — or
 * the exclusion alone when there is no filter.
 */
export function excludeLikeFilter(mt: string | undefined, current: string): string {
  return composeFilter(current, 'and', `@mt <> ${quoted(mt ?? '')}`);
}

/** `(current) and condition`, the `from events where` of the current filter staying in front of the parentheses. */
export function composeFilter(current: string, joiner: 'and' | 'or', condition: string): string {
  const [source, filter] = splitSource(current);
  const cur = filter.trim();
  return cur ? `${source}(${cur}) ${joiner} ${condition}` : condition;
}

/**
 * Rewrites the picker's service clause of `expr` as `@service = …` / `@service in […]` — the
 * built-in field's own name, which the server answers from the event header and its index. Only
 * the picker's own clause (a top-level AND conjunct, in any spelling of the field) is replaced —
 * never duplicated — and a service test the user wrote under a `not` or inside an `or` is left
 * as written. When `expr` has a top-level `or`, it is parenthesised so the selection applies to
 * all of it. Placed after any `@l` clause, before the rest of the user's expression.
 */
export function setServicesClause(expr: string, svcs: Set<string>): string {
  const [source, filter] = splitSource(expr);
  return withSource(source, servicesClause(filter, svcs));
}

function servicesClause(expr: string, svcs: Set<string>): string {
  const conjuncts = topLevelConjuncts(expr);
  const stripped = conjuncts
    ? conjuncts.filter(c => !isServiceClause(c)).join(' and ')
    : `(${expr.trim()})`;
  if (svcs.size === 0) return conjuncts ? stripped : expr.trim();
  const clause = svcs.size === 1
    ? `@service = ${quoted([...svcs][0])}`
    : `@service in [${[...svcs].map(quoted).join(', ')}]`;
  const lvlMatch = stripped.match(/^(@l\s+(?:not\s+in|in)\s*\[[^\]]+\]|@l\s*(?:<>|!=|=)\s*'[^']*')(\s+and\s+|$)/i);
  if (lvlMatch) {
    const rest = stripped.slice(lvlMatch[0].length).trim();
    return rest ? `${lvlMatch[1]} and ${clause} and ${rest}` : `${lvlMatch[1]} and ${clause}`;
  }
  return stripped.trim() ? `${clause} and ${stripped.trim()}` : clause;
}

/**
 * Does this query LOOK like it asks for an aggregation table rather than a list of events?
 *
 * A conservative hint, not the definition. The server decides, by tokenising: its lexer drops
 * any character it has no meaning for, so `select "count"(*)` — quoting an identifier out of
 * SQL habit — is an aggregation to it and not to this regex. The divergence is deliberately
 * ONE-WAY. Under-detecting costs a wasted round trip that `loadEvents` then corrects, because
 * the search endpoint answers such a query by naming the aggregate endpoint. Over-detecting
 * would send an ordinary search to the wrong endpoint and turn it into an error — and `select`
 * is not a reserved word, so `select the cheapest plan` has to stay a text search.
 *
 * Keep this narrower than the server, never wider.
 */
export function isAggregationQuery(expr: string): boolean {
  return /^\s*select\s+(count|sum|min|max|avg)\s*\(/i.test(expr);
}

/** Comma-separated active levels for the `levels=` query param (undefined = all). */
export function levelsParam(levels: Set<string>): string | undefined {
  return levels.size === LEVELS.length ? undefined : [...levels].join(',');
}

