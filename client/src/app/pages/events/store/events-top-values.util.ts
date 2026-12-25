import { AggregationDto } from '../../../core/models/event.model';
import { fmtFull } from './events-volume.util';
import { sharePct } from './events-groups.util';
import { isAggregationQuery, quoted } from './events-filter.util';

/** Value rows the drawer's view shows before it folds the rest into "other values" (design canvas, "LogsNext-top-values"). */
export const TOP_VALUES_DRAWER = 10;
/** …and the phone's sheet ("LogsNext-groups-phone"). */
export const TOP_VALUES_SHEET = 6;

/** What "Top values" is asked of: a property by its filter path, under the name the view is titled with. */
export interface TopValuesTarget {
  /** As a filter writes it: `Provider`, `Headers['X-Id']`, `@service`. */
  path: string;
  /** As the title says it: `Provider`, `Service`. */
  label: string;
}

export interface TopValueRow {
  /** The value, or what a muted row says in its place. */
  text: string;
  /** The group's key; null on a muted row, which stands for no one value. */
  value: string | null;
  count: string;
  share: string;
  /** The bar's width in percent of the largest value's; 0 on a muted row, which has none. */
  bar: number;
  muted: boolean;
}

export interface TopValuesView {
  /** The events counted: every row's, the folded and the absent ones included. */
  total: number;
  /** The values there are, shown or folded; the absent one is not a value. */
  distinct: number;
  rows: TopValueRow[];
  /** Why the numbers are floors, in the server's sentence; empty when they are whole. */
  partial: string;
}

/** `from events where ` (or `select * from events where `) in front of a filter: the same filter, said as a query. */
const SOURCE = /^\s*(?:select\s+\*\s+)?from\s+(?:events|stream)\b\s*(?:where\s+)?/i;

/**
 * The aggregation "Top values" runs, and "Open as table" puts in the search box: the page's
 * filter, counted by the property. Null where the filter is itself an aggregation — its table
 * has no events to count.
 */
export function topValuesQuery(filter: string, path: string): string | null {
  const where = filter.replace(SOURCE, '').trim();
  if (isAggregationQuery(where)) return null;
  return where ? `select count(*) where ${where} group by ${path}` : `select count(*) group by ${path}`;
}

/** The query as the view's hint shows it: `select count(*) … group by Provider`. */
export function topValuesHint(path: string): string {
  return `select count(*) … group by ${path}`;
}

/**
 * A group's key as a filter literal. The answer has every key as text, a number's and a string's
 * alike, so the literal is the one that equals both: a number where the text is a number written
 * the one way a number is (`318`, `-2.5`) — a stored string compares with it as text — and a
 * string for the rest, `true` and `false` among them, which a stored flag equals by its text.
 */
export function topValueLiteral(text: string): string {
  const n = Number(text);
  return text !== '' && Number.isFinite(n) && String(n) === text ? text : quoted(text);
}

/** `path = value` or `path <> value` for a row of the view. */
export function topValueCondition(path: string, value: string, exclude: boolean): string {
  return `${path} ${exclude ? '<>' : '='} ${topValueLiteral(value)}`;
}

const plural = (n: number, one: string, many: string) => `${fmtFull(n)} ${n === 1 ? one : many}`;

/**
 * The answer as the view shows it: the `shown` most frequent values, largest first, each with its
 * share of every event counted and a bar scaled to the largest; then, muted and without a bar,
 * the values folded away and the events that carry none.
 */
export function topValuesView(agg: AggregationDto, shown: number, absent = 'no such property'): TopValuesView {
  const count = (i: number) => agg.rows[i].values[0] ?? 0;
  let total = 0;
  let missing = 0;
  const values: { text: string; n: number }[] = [];
  for (let i = 0; i < agg.rows.length; i++) {
    const key = agg.rows[i].key[0] ?? null;
    const n = count(i);
    total += n;
    if (key === null) missing += n;
    else values.push({ text: key, n });
  }
  // The server sends them largest first; the order is the view's own all the same, so equal counts read the same way twice.
  values.sort((a, b) => b.n - a.n || (a.text < b.text ? -1 : a.text > b.text ? 1 : 0));

  const head = values.slice(0, shown);
  const folded = values.slice(shown);
  const top = head.length ? head[0].n : 0;
  const rows: TopValueRow[] = head.map(v => ({
    text: v.text === '' ? '(empty)' : v.text,
    value: v.text,
    count: fmtFull(v.n),
    share: sharePct(v.n, total),
    bar: top > 0 ? Math.max(1, Math.round((v.n / top) * 1000) / 10) : 0,
    muted: false,
  }));
  const muted = (text: string, n: number): TopValueRow =>
    ({ text, value: null, count: fmtFull(n), share: sharePct(n, total), bar: 0, muted: true });
  if (folded.length) rows.push(muted(plural(folded.length, 'other value', 'other values'), folded.reduce((s, v) => s + v.n, 0)));
  if (missing > 0) rows.push(muted(absent, missing));

  return { total, distinct: values.length, rows, partial: agg.partial ? (agg.partialReason?.trim() || 'The count is not complete.') : '' };
}

/** `in 12 431 events of the current filter and range`. */
export function topValuesScope(view: TopValuesView): string {
  return `in ${plural(view.total, 'event', 'events')} of the current filter and range`;
}

/** `14 distinct values`. */
export function topValuesFooter(view: TopValuesView): string {
  return plural(view.distinct, 'distinct value', 'distinct values');
}

/** The rows as a table for the clipboard: tab-separated, a header first, the numbers without their grouping. */
export function topValuesTable(label: string, view: TopValuesView): string {
  const plain = (s: string) => s.replace(/\u202F/g, '');
  const cell = (s: string) => s.replace(/[\t\r\n]+/g, ' ');
  return [`${cell(label)}\tEvents\tShare`, ...view.rows.map(r => `${cell(r.text)}\t${plain(r.count)}\t${r.share}`)].join('\n');
}
