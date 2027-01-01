import { McpBuiltInTool, McpInputSchema, McpMaskedBy, McpReads, McpSignal, McpToolGroup } from '../../../../core/models/mcp.model';
import { JsonDigits, parseExactJson, writeExactJson } from '../../../../shared/utils/exact-json';

/**
 * How Settings → AI / MCP writes things down: numbers, windows, times, tokens, placeholders,
 * and the snippets a client is connected with. Pure functions — the tabs call them from
 * computeds, and the spec next to this file pins what each one prints.
 */

// ── Numbers and time ──────────────────────────────────────────────────────────

/** `48310` → `48 310`, with a no-break space so a figure never wraps. A missing value is a dash. */
export function fmtCount(n: number | null | undefined): string {
  if (n === null || n === undefined || !Number.isFinite(n)) return '—';
  return Math.round(n).toString().replace(/\B(?=(\d{3})+(?!\d))/g, ' ');
}

/**
 * A window in minutes as a person writes it: `15 min`, `90 min`, `24 h`, `7 d`. A single day is
 * said in hours, and a window that is no whole number of hours in minutes: one number and one
 * unit, always. A form is filled with this and saved through {@link parseWindow}, so whatever
 * is printed here has to read back there as the same number.
 */
export function fmtWindow(minutes: number): string {
  if (!Number.isFinite(minutes) || minutes <= 0) return '—';
  if (minutes % 1440 === 0 && minutes >= 2880) return `${minutes / 1440} d`;
  if (minutes % 60 === 0) return `${minutes / 60} h`;
  return `${minutes} min`;
}

/** Minutes in a unit of a window, by the unit's first letter. */
const WINDOW_UNITS: Readonly<Record<string, number>> = { w: 10_080, d: 1_440, h: 60, m: 1 };

/**
 * The same, read back: `15m`, `90 min`, `24h`, `7 d`, `1w` → minutes — and the compound form a
 * person also writes, `1 h 30 min` or `1h30m`: units from the largest down, each at most once.
 * A bare number is refused rather than guessed at — `48` after `24 h` means hours to the person
 * typing and minutes to the API.
 */
export function parseWindow(text: string): number | null {
  const source = text ?? '';
  // Sticky: each part has to start exactly where the one before it ended.
  const part = /\s*(\d+(?:[.,]\d+)?)\s*(weeks?|w|days?|d|hours?|h|minutes?|mins?|m)(?![a-z])\s*/iy;
  let minutes = 0;
  let smallest = Infinity;
  let at = 0;
  while (at < source.length) {
    part.lastIndex = at;
    const m = part.exec(source);
    if (!m) return null;
    const unit = WINDOW_UNITS[m[2][0].toLowerCase()];
    if (unit >= smallest) return null;
    smallest = unit;
    minutes += parseFloat(m[1].replace(',', '.')) * unit;
    at = part.lastIndex;
  }
  return Number.isFinite(minutes) && minutes >= 1 ? Math.round(minutes) : null;
}

/**
 * True when two windows as typed are the same window: `24h` is what `24 h` says, and a form
 * that holds one where it was filled with the other has nothing unsaved. Text that is no
 * window is the same only as the same text.
 */
export function sameWindow(a: string, b: string): boolean {
  if (a === b) return true;
  const minutes = parseWindow(a);
  return minutes !== null && minutes === parseWindow(b);
}

/**
 * What a number field holds, as a count: a whole number, or null while the field is empty or
 * holds no number. Empty is not turned into zero — a field cleared to be retyped would show a
 * `0` nobody typed. Whether the count will do is asked when the form is saved ({@link isCount}).
 */
export function asCount(value: unknown): number | null {
  if (value === null || value === undefined || value === '') return null;
  const n = Math.floor(Number(value));
  return Number.isFinite(n) ? n : null;
}

/** True for a count a limit can be: a whole number above zero. */
export function isCount(value: number | null | undefined): value is number {
  return typeof value === 'number' && Number.isInteger(value) && value > 0;
}

const pad = (n: number): string => String(n).padStart(2, '0');

/** `09:14:31`, in the browser's zone. */
export function clockTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

/** `2026-11-10`, in the browser's zone. */
export function dayOf(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

/**
 * When a profile last called, the way a list wants it: the gap while it is short, the clock
 * for earlier today, then `yesterday`, then the date.
 */
export function lastCall(iso: string | null, now: number = Date.now()): string {
  if (!iso) return 'never';
  const at = new Date(iso);
  const t = at.getTime();
  if (Number.isNaN(t)) return 'never';
  const gap = now - t;
  if (gap < 60_000) return 'just now';
  if (gap < 3_600_000) return `${Math.floor(gap / 60_000)} min ago`;
  if (gap < 6 * 3_600_000) return `${Math.floor(gap / 3_600_000)} h ago`;
  const today = new Date(now);
  if (at.toDateString() === today.toDateString()) return `${pad(at.getHours())}:${pad(at.getMinutes())}`;
  if (at.toDateString() === new Date(now - 86_400_000).toDateString()) return 'yesterday';
  return dayOf(iso);
}

// ── Signals ───────────────────────────────────────────────────────────────────

/** The signals, in the order the section lists them. */
export const SIGNALS: readonly { id: McpSignal; label: string }[] = [
  { id: 'logs',    label: 'Logs' },
  { id: 'traces',  label: 'Traces' },
  { id: 'metrics', label: 'Metrics' },
];

/** What a call can have read, in the same order. */
export const READS: readonly { id: McpReads; label: string }[] = [...SIGNALS, { id: 'alerts', label: 'Alerts' }];

/** What the built-in tools are listed under: the signals, and what is kept here for people. */
export const TOOL_GROUPS: readonly { id: McpToolGroup; label: string; hint: string }[] = [
  { id: 'logs',    label: 'Logs',    hint: 'events of the services below' },
  { id: 'traces',  label: 'Traces',  hint: 'spans of the services below' },
  { id: 'metrics', label: 'Metrics', hint: 'series whose service.name is below' },
  { id: 'queries', label: 'Queries', hint: 'kept for people on the Query page' },
  { id: 'alerts',  label: 'Alerts',  hint: 'of the signals switched on above' },
];

/** What the `writes` beside a tool says. */
export const WRITES_NOTE = 'writes — saves something for people.';

/** What a store of each signal is called in a sentence: "the trace store". */
const STORE_OF: Readonly<Record<McpReads, string>> = {
  logs: 'the log store', traces: 'the trace store', metrics: 'the metric store', alerts: 'the alerts',
};

/** What a recorded call read: a record written before there were other signals was a log call. */
export function signalOf(signal: string | null | undefined): McpReads {
  return READS.find(r => r.id === signal)?.id ?? 'logs';
}

/** True for a tool of something this server keeps nothing of, whatever the switches say: `kept` are the signals it keeps. */
export function isNotKept(tool: McpBuiltInTool, kept: readonly McpSignal[] | undefined): boolean {
  return tool.available === false || (tool.signal !== 'alerts' && !!kept && !kept.includes(tool.signal));
}

/**
 * What one row of a call's answer is, by what it read: a trace search answers traces, a trace
 * read its spans, a log tool — a published one under any name included — events.
 */
export function rowsNoun(signal: McpReads, tool: string | null | undefined, n: number | null | undefined): string {
  const one = n === 1;
  if (tool?.startsWith('queries_')) return one ? 'query' : 'queries';
  if (tool === 'alerts_history') return one ? 'entry' : 'entries';
  if (tool === 'alerts_preview') return one ? 'value' : 'values';
  if (tool?.startsWith('alerts_')) return one ? 'rule' : 'rules';
  if (tool === 'metrics_catalog') return one ? 'row' : 'rows';
  if (signal === 'traces') {
    if (tool === 'traces_search') return one ? 'trace' : 'traces';
    if (tool === 'traces_get' || tool === 'traces_fields') return one ? 'span' : 'spans';
    return one ? 'row' : 'rows';
  }
  if (signal === 'metrics') return 'series';
  return one ? 'event' : 'events';
}

// ── Tools ─────────────────────────────────────────────────────────────────────

/**
 * A built-in tool as the section lists it: one the server offers, or one that comes with a later
 * update — drawn in its place, greyed, and never switched on. Once the server lists a tool of
 * that name, the server's own takes its place.
 */
export interface ToolEntry {
  name: string;
  /** The short title `tools/list` gives it. */
  title: string;
  description: string;
  signal: McpReads;
  group: McpToolGroup;
  takesFreeFilter: boolean;
  /** It saves something for people: a switch of a whole group leaves it as it is. */
  writes: boolean;
  /** The server's tool; null for one that comes later. */
  tool: McpBuiltInTool | null;
}

/** The tools of a later update, each after the tool it is listed behind (null: at the end of its signal). */
const LATER_TOOLS: readonly (Omit<ToolEntry, 'tool' | 'group' | 'writes'> & { signal: McpSignal; after: string | null })[] = [
  {
    name: 'traces_aggregate', title: 'Count and p95 over spans', signal: 'traces', takesFreeFilter: true, after: 'traces_get',
    description: 'A table over spans: count and p95 by service and operation',
  },
  {
    name: 'metrics_query', title: 'Metric series', signal: 'metrics', takesFreeFilter: true, after: null,
    description: 'One metric over a window: rate, quantile, grouped; exemplars',
  },
];

/** The built-in tools by group, in the server's order, with those of a later update in their places. */
export function toolEntries(tools: readonly McpBuiltInTool[]): ToolEntry[] {
  const out: ToolEntry[] = tools.map(t => ({
    name: t.name, title: t.title, description: t.description, signal: t.signal ?? 'logs', takesFreeFilter: t.takesFreeFilter, tool: t,
    group: t.group ?? t.signal ?? 'logs', writes: !!t.writes,
  }));
  for (const later of LATER_TOOLS) {
    if (out.some(e => e.name === later.name)) continue;
    const { after, ...entry } = later;
    const at = after === null ? -1 : out.findIndex(e => e.name === after);
    const lastOfSignal = out.map(e => e.group).lastIndexOf(entry.signal);
    const index = at >= 0 ? at + 1 : lastOfSignal >= 0 ? lastOfSignal + 1 : out.length;
    out.splice(index, 0, { ...entry, group: entry.signal, writes: false, tool: null });
  }
  // Each group in the order above.
  return TOOL_GROUPS.flatMap(g => out.filter(e => e.group === g.id));
}

/** `logs_search, logs_aggregate, logs_query, traces_search`: the tools a profile's Free-form filters switch withdraws. */
export function freeFilterTools(tools: readonly McpBuiltInTool[]): string[] {
  return toolEntries(tools).filter(e => e.takesFreeFilter).map(e => e.name);
}

/** What the greyed-out tools of a later update say when asked. */
export const LATER_NOTE = 'Comes with a later update: the server does not offer it yet.';

/** The three arguments every published tool takes besides its own. */
const COMMON_ARGUMENTS: ReadonlySet<string> = new Set(['from', 'to', 'cursor']);

/**
 * A tool's arguments in one line — `merchantId, reason?` — an optional one with a question
 * mark. `ownOnly` leaves out the window and the cursor, which every published tool has.
 */
export function signatureOf(schema: McpInputSchema | null | undefined, ownOnly = false, separator = ', '): string {
  const required = new Set(schema?.required ?? []);
  return Object.keys(schema?.properties ?? {})
    .filter(name => !ownOnly || !COMMON_ARGUMENTS.has(name))
    .map(name => (required.has(name) ? name : name + '?'))
    .join(separator);
}

/** What a call's status is to the eye: fine, cut short, or not answered. */
export function statusTone(status: string | null | undefined): 'ok' | 'warn' | 'err' | '' {
  switch (status) {
    case 'OK': return 'ok';
    case 'Trimmed': return 'warn';
    case 'Refused':
    case 'Timed out':
    case 'Failed': return 'err';
    default: return '';
  }
}

/** A refusal's kind in the words of a sentence: "refused by …". `unavailable` is the store of the call's signal. */
const REFUSAL_KINDS: Readonly<Record<string, string>> = {
  input: 'the arguments',
  limit: 'a limit',
  masking: 'the masking rules',
  scope: 'the profile’s scope',
};

/** What refused a call, for "Refused by …": the store a call could not read is the one of its signal. */
export function refusedBy(kind: string | null | undefined, signal: string | null | undefined): string {
  if (kind === 'unavailable') return STORE_OF[signalOf(signal)];
  return REFUSAL_KINDS[kind ?? ''] ?? 'the server';
}

/**
 * JSON as sent, laid out for reading; text that is not JSON is shown as it is. A whole number
 * keeps the digits it was sent with: a 64-bit id read the plain way would be shown as another
 * number than the one in the filter beside it.
 */
export function prettyJson(text: string | null | undefined): string {
  if (!text) return '';
  try { return writeExactJson(parseExactJson(text), 2); } catch { return text; }
}

// ── Highlighting ──────────────────────────────────────────────────────────────

/** A run of text and what it is: plain, a token, a `{parameter}`, or a stored value an answer hides. */
export interface Segment {
  text: string;
  kind: '' | 'token' | 'param' | 'raw';
}

const TOKEN = /h:[0-9a-f]{12}/g;

/** Splits a text at its masking tokens (`h:` and twelve hex digits). */
export function tokenSegments(text: string | null | undefined): Segment[] {
  const out: Segment[] = [];
  if (!text) return out;
  let last = 0;
  for (const m of text.matchAll(TOKEN)) {
    if (m.index > last) out.push({ text: text.slice(last, m.index), kind: '' });
    out.push({ text: m[0], kind: 'token' });
    last = m.index + m[0].length;
  }
  if (last < text.length) out.push({ text: text.slice(last), kind: '' });
  return out;
}

/** True when a text carries at least one masking token. */
export function hasToken(text: string | null | undefined): boolean {
  return !!text && text.search(/h:[0-9a-f]{12}/) >= 0;
}

/**
 * A placeholder's name, by the server's rule (`FilterTemplate.IsIdentifier`): a letter, then
 * letters, digits or underscores — 32 characters at most. Braces around anything else are text.
 */
const PLACEHOLDER_NAME = /^[A-Za-z][A-Za-z0-9_]{0,31}$/;

/**
 * Splits a filter template at its `{parameter}` placeholders. A brace inside a quoted string
 * is text — `@mt = 'Order {OrderId} shipped'` has no placeholder — which is the server's rule
 * too, so what is highlighted here is what will be bound there.
 */
export function placeholderSegments(filter: string | null | undefined): Segment[] {
  const out: Segment[] = [];
  if (!filter) return out;
  let plain = '';
  const flush = () => { if (plain) { out.push({ text: plain, kind: '' }); plain = ''; } };
  for (let i = 0; i < filter.length; i++) {
    const ch = filter[i];
    if (ch === '\'') {
      // A string literal runs to its closing quote; a backslash keeps the next character.
      let end = i + 1;
      while (end < filter.length && filter[end] !== '\'') end += filter[end] === '\\' ? 2 : 1;
      plain += filter.slice(i, Math.min(end + 1, filter.length));
      i = end;
      continue;
    }
    if (ch === '{') {
      const close = filter.indexOf('}', i + 1);
      const name = close > i ? filter.slice(i + 1, close) : '';
      if (PLACEHOLDER_NAME.test(name)) {
        flush();
        out.push({ text: `{${name}}`, kind: 'param' });
        i = close;
        continue;
      }
    }
    plain += ch;
  }
  flush();
  return out;
}

/** The names of a template's placeholders, each once, in the order they first appear. */
export function placeholderNames(filter: string | null | undefined): string[] {
  const names: string[] = [];
  for (const s of placeholderSegments(filter)) {
    const name = s.text.slice(1, -1);
    if (s.kind === 'param' && !names.includes(name)) names.push(name);
  }
  return names;
}

/**
 * A stored value as an answer's cell would spell it, so the two can be compared.
 *
 * The stored value is read with its digits kept (see `parseExactJson`): a 64-bit id is the
 * stored digits here, hidden or not. `sent` is the cell it is compared with; where the cell,
 * read as the stored value was read, is that very value, nothing was hidden and the cell's
 * own spelling of it is the answer.
 */
export function cellText(value: unknown, sent?: string): string {
  if (typeof value === 'string') return value;
  if (value === undefined) return '';
  return sent !== undefined && readsAs(sent, value) ? sent : writeExactJson(value);
}

/** True when a cell's text, read as the stored value was read, is that value. */
function readsAs(sent: string, stored: unknown): boolean {
  if (typeof stored === 'number') return sent.trim() !== '' && Number(sent) === stored;
  if (stored instanceof JsonDigits) return sent.trim() === stored.text;
  if (stored !== null && typeof stored === 'object') {
    try { return writeExactJson(parseExactJson(sent)) === writeExactJson(stored); } catch { return false; }
  }
  return false;
}

/**
 * A stored value next to what an answer carries instead of it: the part that differs, with
 * what stands before and after it in both. Null when the two are the same — nothing was hidden.
 */
export function hiddenSpan(stored: string, sent: string): { head: string; stored: string; sent: string; tail: string } | null {
  if (stored === sent) return null;
  const max = Math.min(stored.length, sent.length);
  let head = 0;
  while (head < max && stored[head] === sent[head]) head++;
  let tail = 0;
  while (tail < max - head && stored[stored.length - 1 - tail] === sent[sent.length - 1 - tail]) tail++;
  return {
    head: stored.slice(0, head),
    stored: stored.slice(head, stored.length - tail),
    sent: sent.slice(head, sent.length - tail),
    tail: stored.slice(stored.length - tail),
  };
}

/**
 * A stored value and what an answer sends in its place, as runs for each side: the part that
 * differs is raw on the stored side and the answer's on the sent one. Never half a token: one
 * that would begin in the part both share at the start, or end in the part they share at the
 * end — `https://…` sent as `h:3f1a09c27b55` shares its `h` — is marked whole.
 */
export function valueRuns(stored: string, sent: string): { stored: Segment[]; sent: Segment[] } {
  const span = hiddenSpan(stored, sent);
  if (!span) return { stored: [{ text: stored, kind: '' }], sent: [{ text: sent, kind: '' }] };
  let head = span.head.length;
  let tail = span.tail.length;
  for (const m of sent.matchAll(TOKEN)) {
    const start = m.index;
    const end = start + m[0].length;
    if (start < head && end > head) head = start;
    if (start < sent.length - tail && end > sent.length - tail) tail = sent.length - end;
  }
  const runs = (text: string, kind: Segment['kind']): Segment[] => [
    { text: text.slice(0, head), kind: '' as const },
    { text: text.slice(head, text.length - tail), kind },
    { text: text.slice(text.length - tail), kind: '' as const },
  ].filter(part => part.text.length > 0);
  return { stored: runs(stored, 'raw'), sent: runs(sent, 'token') };
}

// ── What was hidden ───────────────────────────────────────────────────────────

/** One line of a masking breakdown: what was hidden, what hid it, how many times. */
export interface MaskedLine {
  what: string;
  by: 'field rule' | 'Strict mode' | 'detector';
  count: number;
}

const HIDDEN_WHOLE: Readonly<Record<string, string>> = {
  unscannable: 'unscannable text',
  tooDeep: 'nested too deep',
};

/**
 * A call's masking breakdown as lines, largest first. `detectorNames` turns a detector's id
 * into the name Settings lists it under.
 */
export function maskedLines(by: McpMaskedBy | null | undefined, detectorNames: Readonly<Record<string, string>> = {}): MaskedLine[] {
  const lines: MaskedLine[] = [];
  for (const [what, count] of Object.entries(by?.rules ?? {})) lines.push({ what, by: 'field rule', count });
  for (const [what, count] of Object.entries(by?.strict ?? {})) lines.push({ what, by: 'Strict mode', count });
  for (const [id, count] of Object.entries(by?.detectors ?? {})) {
    lines.push({ what: detectorNames[id] ?? HIDDEN_WHOLE[id] ?? id, by: 'detector', count });
  }
  return lines.sort((a, b) => b.count - a.count || a.what.localeCompare(b.what));
}

/** `6 values replaced: 5 by field rules, 1 by detectors.` */
export function maskedSentence(total: number, groups: { rules: number; strict: number; detectors: number }): string {
  if (total === 0) return 'Nothing in this event is hidden.';
  const parts: string[] = [];
  if (groups.rules) parts.push(`${fmtCount(groups.rules)} by field rules`);
  if (groups.strict) parts.push(`${fmtCount(groups.strict)} by Strict mode`);
  if (groups.detectors) parts.push(`${fmtCount(groups.detectors)} by detectors`);
  return `${fmtCount(total)} ${total === 1 ? 'value' : 'values'} replaced: ${parts.join(', ')}.`;
}

/** The sum of one group of a breakdown. */
export function sumOf(counts: Record<string, number> | null | undefined): number {
  let sum = 0;
  for (const n of Object.values(counts ?? {})) sum += n;
  return sum;
}

// ── One span ──────────────────────────────────────────────────────────────────

/** Nanoseconds as the server gave them — a number, or its digits where a double would change them. */
function nanosOf(value: unknown): bigint | null {
  try {
    if (value instanceof JsonDigits) return BigInt(value.text);
    if (typeof value === 'number' && Number.isFinite(value)) return BigInt(Math.trunc(value));
    if (typeof value === 'string' && /^\d+$/.test(value)) return BigInt(value);
  } catch {
    // Not a whole number: shown as nothing.
  }
  return null;
}

/** A span's start, in nanoseconds since the epoch, as an instant to the millisecond: `2026-12-02T09:12:44.103Z`. */
export function startOfSpan(nanos: unknown): string {
  const n = nanosOf(nanos);
  if (n === null) return '—';
  const at = new Date(Number(n / 1_000_000n));
  return Number.isNaN(at.getTime()) ? '—' : at.toISOString();
}

/** A span's duration, in nanoseconds, in milliseconds: `836 ms`, `4.2 ms`, `0.31 ms`. */
export function durationOfSpan(nanos: unknown): string {
  const n = nanosOf(nanos);
  if (n === null) return '—';
  const ms = Number(n) / 1e6;
  if (ms >= 10) return `${fmtCount(Math.round(ms))} ms`;
  if (ms >= 1) return `${Number(ms.toFixed(1))} ms`;
  return `${Number(ms.toPrecision(2))} ms`;
}

/** What an action is called in a sentence: `hash`, `keep last 4`. */
const ACTION_WORDS: Readonly<Record<string, string>> = { hash: 'hash', remove: 'remove', keepLast4: 'keep last 4', keep: 'keep' };

/** A name inside a sentence: `Card number` → `card number`, while `IIN / BIN` and the `JWT` of a name stay as they are. */
function inSentence(name: string): string {
  return /^\p{Lu}\p{Ll}/u.test(name) ? name.charAt(0).toLowerCase() + name.slice(1) : name;
}

/**
 * What hid a value an answer carries, in words: `rule url.full · hash`, `detector · card number`,
 * `detector · nested too deep`. A value nothing hid went as stored — let through by a keep, which
 * the detectors leave alone, or looked through by detectors that found nothing, or by none at
 * all; the answer does not say which, so neither do these words.
 */
export function hiddenByText(
  by: readonly string[] | null | undefined,
  rules: readonly { id: string; field: string; action: string }[],
  detectors: readonly { id: string; name: string }[],
): string {
  if (!by?.length) return 'nothing: sent as stored';
  return by.map(entry => {
    if (entry.startsWith('rule:')) {
      const rule = rules.find(r => r.id === entry.slice(5));
      return rule ? `rule ${rule.field} · ${ACTION_WORDS[rule.action] ?? rule.action}` : 'a field rule';
    }
    if (entry === 'rule') return 'a field rule';
    if (entry === 'strict') return 'Strict mode';
    if (entry.startsWith('detector:')) {
      // A value nested too deep to walk, or a text a detector took too long over, is hidden whole
      // and counted as the detectors': named as the record of calls names it (maskedLines).
      const id = entry.slice(9);
      return `detector · ${inSentence(detectors.find(d => d.id === id)?.name ?? HIDDEN_WHOLE[id] ?? id)}`;
    }
    return entry;
  }).join(', ');
}

/**
 * What an answer hid of one span, in a sentence: `7 values replaced: 5 by field rules, the span
 * name among them, 2 by detectors; 1 attribute removed.` An attribute a rule leaves out counts
 * as the rule's in the figures: it is told apart here, as removed rather than replaced.
 */
export function spanMaskedSentence(
  masked: { total: number; rules: Record<string, number>; strict: Record<string, number>; detectors: Record<string, number> } | null | undefined,
  removed: number,
  nameBy: readonly string[] | null | undefined,
): string {
  if (!masked || masked.total === 0) return 'Nothing in this span is hidden.';
  const replaced = Math.max(0, masked.total - removed);
  const gone = removed > 0 ? `${fmtCount(removed)} ${removed === 1 ? 'attribute' : 'attributes'} removed` : '';
  if (replaced === 0) return `${gone.charAt(0).toUpperCase()}${gone.slice(1)}.`;
  const name = nameBy ?? [];
  // The span name goes with the group that hid it: a rule, else Strict mode, else a detector.
  const nameIn = name.some(b => b.startsWith('rule')) ? 'rules' : name.includes('strict') ? 'strict'
    : name.some(b => b.startsWith('detector:')) ? 'detectors' : null;
  const groups: { id: string; n: number; words: string }[] = [
    { id: 'rules', n: Math.max(0, sumOf(masked.rules) - removed), words: 'by field rules' },
    { id: 'strict', n: sumOf(masked.strict), words: 'by Strict mode' },
    { id: 'detectors', n: sumOf(masked.detectors), words: 'by detectors' },
  ];
  const parts = groups.filter(g => g.n > 0)
    .map(g => `${fmtCount(g.n)} ${g.words}` + (g.id === nameIn ? ', the span name among them' : ''));
  return `${fmtCount(replaced)} ${replaced === 1 ? 'value' : 'values'} replaced: ${parts.join(', ')}` + (gone ? `; ${gone}.` : '.');
}

// ── Connecting a client ───────────────────────────────────────────────────────

export type McpClientKind = 'claude-code' | 'cursor' | 'vscode' | 'other';

/** A snippet to copy, with the sentence that says where it goes. */
export interface ClientSnippet {
  label: string;
  code: string;
}

/** The variable every snippet reads the key from: the key itself never goes into a file. */
export const KEY_VARIABLE = 'AMETO_MCP_KEY';

/** The protocol revision the endpoint serves without a session. */
export const PROTOCOL_REVISION = '2026-07-28';

/** How to connect a client of this kind to the endpoint at `url`. */
export function clientSnippets(kind: McpClientKind, url: string): ClientSnippet[] {
  switch (kind) {
    case 'claude-code':
      return [
        {
          label: '1. Put the profile key into an environment variable, then run',
          code: `claude mcp add --transport http ameto ${url} \\\n  --header "Authorization: Bearer $${KEY_VARIABLE}"`,
        },
        {
          label: '2. Or share the server with the team: .mcp.json in the repository root',
          code: JSON.stringify({
            mcpServers: { ameto: { type: 'http', url, headers: { Authorization: `Bearer \${${KEY_VARIABLE}}` } } },
          }, null, 2),
        },
      ];
    case 'cursor':
      return [{
        label: '.cursor/mcp.json in the project, or ~/.cursor/mcp.json for every project',
        code: JSON.stringify({
          mcpServers: { ameto: { url, headers: { Authorization: `Bearer \${env:${KEY_VARIABLE}}` } } },
        }, null, 2),
      }];
    case 'vscode':
      return [{
        label: '.vscode/mcp.json in the workspace; VS Code asks for the key once and keeps it',
        code: JSON.stringify({
          inputs: [{ type: 'promptString', id: 'ameto-mcp-key', description: 'AMeto profile key', password: true }],
          servers: { ameto: { type: 'http', url, headers: { Authorization: 'Bearer ${input:ameto-mcp-key}' } } },
        }, null, 2),
      }];
    default:
      return [
        {
          label: 'Any client that speaks Streamable HTTP: this address and one header',
          code: `URL     ${url}\nHeader  Authorization: Bearer <profile key>`,
        },
        {
          // A request of revision 2026-07-28 carries no session: the method is named in a header
          // as well, and the revision and the client's capabilities ride in the request itself.
          label: 'To check a key from a terminal: the tools it is offered',
          code: `curl -s ${url} \\\n  -H "Authorization: Bearer $${KEY_VARIABLE}" \\\n  -H "Content-Type: application/json" \\\n`
              + `  -H "Accept: application/json, text/event-stream" \\\n  -H "MCP-Protocol-Version: ${PROTOCOL_REVISION}" \\\n`
              + `  -H "Mcp-Method: tools/list" \\\n`
              + `  -d '${JSON.stringify({
                jsonrpc: '2.0', id: 1, method: 'tools/list',
                params: { _meta: { 'io.modelcontextprotocol/protocolVersion': PROTOCOL_REVISION, 'io.modelcontextprotocol/clientCapabilities': {} } },
              })}'`,
        },
      ];
  }
}
