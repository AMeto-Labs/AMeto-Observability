import { format } from 'date-fns';

import { QueryTableDto } from '../../../core/models/query.model';
import { JsonDigits, writeExactJson } from '../../../shared/utils/exact-json';
import { DocumentFormat, documentFormat } from '../../../shared/utils/document-tree';

/** One value of the answer as the table draws it. */
export interface Cell {
  readonly text: string;
  /** The value has no text of its own: there was none, or it is empty. */
  readonly absent: boolean;
  readonly badge: DocumentFormat | null;
  readonly trace: string | null;
}

const TRACE_ID   = /^[0-9a-f]{32}$/;
const TIMESTAMP  = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$/;
/** Not `00`: a code is not a number however many digits it has. */
const NUMBER     = /^-?(?:0|[1-9]\d{0,17})(?:\.\d+)?$/;
const PREVIEW    = 300;

/** The value as text, whole: what copy, CSV and the value's own panel take. */
export function textOf(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'string') return value;
  if (typeof value === 'object' && !(value instanceof JsonDigits)) return writeExactJson(value);
  return String(value);
}

export function cellOf(value: unknown): Cell {
  if (value === null || value === undefined) return { text: '—', absent: true, badge: null, trace: null };
  if (value === '') return { text: '(empty)', absent: true, badge: null, trace: null };
  if (typeof value === 'string') {
    if (TRACE_ID.test(value)) return { text: shortId(value), absent: false, badge: null, trace: value };
    if (TIMESTAMP.test(value)) return { text: localTime(value), absent: false, badge: null, trace: null };
    return { text: preview(value), absent: false, badge: documentFormat(value), trace: null };
  }
  const isPart = typeof value === 'object' && !(value instanceof JsonDigits);
  return { text: preview(textOf(value)), absent: false, badge: isPart ? 'json' : null, trace: null };
}

export function shortId(id: string): string {
  return `${id.slice(0, 8)}…${id.slice(-4)}`;
}

const preview = (text: string) => text.slice(0, PREVIEW).replace(/\s+/g, ' ').trim();

/** In the reader's own time zone, as the Logs page shows a time. */
function localTime(iso: string): string {
  const date = new Date(iso);
  return isNaN(date.getTime()) ? iso : format(date, 'yyyy-MM-dd HH:mm:ss.SSS');
}

/** How a column is laid out: a number goes to the right, and a text gets the room it needs, within reason. */
export interface ColumnLayout {
  readonly name: string;
  readonly numeric: boolean;
  /** In pixels: what it has at the least. */
  readonly width: number;
  /** A long text takes what the others leave. */
  readonly grows: boolean;
}

const SAMPLE_ROWS = 200;

export function layoutOf(table: QueryTableDto): ColumnLayout[] {
  const sample = table.rows.slice(0, SAMPLE_ROWS);
  return table.columns.map((column, c) => {
    let longest = column.name.length;
    let values  = 0;
    let numeric = true;
    let badge   = false;
    for (const row of sample) {
      const value = row[c];
      if (value === null || value === undefined) continue;
      values++;
      const cell = cellOf(value);
      if (cell.badge) badge = true;
      longest = Math.max(longest, cell.text.length + (cell.badge ? 6 : 0));
      if (!isNumber(value)) numeric = false;
    }
    numeric &&= values > 0;
    // About the width of a digit at the table's size, and the padding of the cell.
    const width = Math.min(Math.max(longest * 7 + 24, 64), badge ? 420 : 340);
    const grows = badge || (!numeric && width >= 340);
    return { name: column.name, numeric, width: grows ? Math.min(width, 260) : width, grows };
  });
}

/** A number, or a text that is plainly one: amounts are often logged as `25.000000`. */
export function isNumber(value: unknown): boolean {
  return typeof value === 'number' || value instanceof JsonDigits || (typeof value === 'string' && NUMBER.test(value));
}

/** What the answer holds, in words: "42 traces", "3 118 of 5 000 groups". */
export function countOf(table: QueryTableDto): string {
  const shown = table.rows.length;
  const only  = table.columns.filter(c => c.role === 'key');
  const [one, many] =
    table.kind === 'rows' ? ['row', 'rows'] :
    only.length === 1 && only[0].name === '@tr' ? ['trace', 'traces'] :
    only.length === 1 && only[0].name === '@service' ? ['service', 'services'] :
    only.length === 0 ? ['row', 'rows'] : ['group', 'groups'];
  const all = table.groupsFound;
  if (all !== undefined && all > shown) return `${shown.toLocaleString()} of ${all.toLocaleString()} ${many}`;
  return `${table.more ? 'first ' : ''}${shown.toLocaleString()} ${shown === 1 ? one : many}`;
}

/** The whole answer for a spreadsheet: every value in full, in the order of the table. */
export function csvOf(table: QueryTableDto): string {
  const lines = [table.columns.map(c => csvField(c.name))];
  for (const row of table.rows) lines.push(table.columns.map((_, i) => csvField(row[i])));
  // With the mark a spreadsheet tells UTF-8 by.
  return '\ufeff' + lines.map(l => l.join(',')).join('\r\n') + '\r\n';
}

function csvField(value: unknown): string {
  let text = textOf(value);
  // A log may hold a text a stranger wrote; one that starts so would be run as a formula.
  if (typeof value === 'string' && /^[=+\-@\t\r]/.test(text) && !NUMBER.test(text)) text = `'${text}`;
  // A tab and a semicolon too: what some spreadsheets take for the end of a cell.
  return /[",;\t\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

/** The bars of an answer: its first text and its first number; or what it lacks for them. */
export type ChartData =
  | { readonly kind: 'bars'; readonly label: string; readonly value: string; readonly bars: readonly Bar[]; readonly left: number }
  | { readonly kind: 'missing'; readonly why: string };

export interface Bar {
  readonly label: string;
  readonly shown: string;
  /** 0 to 1, of the largest. */
  readonly part: number;
}

const MAX_BARS = 40;

export function chartOf(table: QueryTableDto): ChartData {
  if (table.rows.length === 0) return { kind: 'missing', why: 'There are no rows to draw.' };
  const layout = layoutOf(table);
  const value  = layout.findIndex((l, i) => l.numeric && table.columns[i].role !== 'key');
  if (value < 0) return { kind: 'missing', why: 'A chart needs a column of numbers: count(*), or max(duration).' };
  const label = table.columns.findIndex((c, i) => i !== value && (c.role === 'key' || !layout[i].numeric));
  if (label < 0) return { kind: 'missing', why: 'A chart needs a column to name its bars by: add one to select, or group by it.' };

  const rows = table.rows
    .map(row => ({ label: cellOf(row[label]).text, number: Number(textOf(row[value]) || NaN) }))
    .filter(r => Number.isFinite(r.number));
  const top = Math.max(...rows.slice(0, MAX_BARS).map(r => r.number), 0);
  return {
    kind: 'bars', label: table.columns[label].name, value: table.columns[value].name,
    bars: rows.slice(0, MAX_BARS).map(r => ({
      label: r.label,
      shown: r.number.toLocaleString(undefined, { maximumFractionDigits: 3 }),
      part:  top > 0 ? Math.max(r.number, 0) / top : 0,
    })),
    left: Math.max(rows.length - MAX_BARS, 0),
  };
}
