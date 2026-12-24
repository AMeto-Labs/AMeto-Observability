import { QueryTableDto } from '../../../core/models/query.model';
import { jvJoinKey } from '../../../shared/components/json-viewer/json-viewer.actions';
import { AggregateCall, SelectItem, aggregateCall, clausesOf, selectItems } from './query-text';

/** Where a column's values came from, as the query that was answered says it. */
export interface ColumnSource {
  /** The field: `Body`, `fromJson(Payload).order`. */
  readonly field: string;
  /** The aggregate the column is, when it is one. */
  readonly call: AggregateCall | null;
}

/** A path without brackets and `@Properties`: `@Properties['1'].Id` and `['1'].Id` are both `1.Id`. */
export const bare = (expr: string) => expr
  .replace(/@Properties(?=[.[])/gi, '')
  .replace(/\['((?:[^'\\]|\\.|'')*)'\]|\[([A-Za-z_]\w*)\]/g, (_, quoted, name) => `.${quoted ?? name}`)
  .replace(/(^|\()\./g, '$1');
/** As it stands over a column. */
const heading = (expr: string) => bare(expr).replace(/\s+/g, '').toLowerCase();
/** Whether two spellings are one field. */
export const same = (a: string, b: string) => heading(a) === heading(b);

/** The field behind a column, or null where the page cannot tell it from the text. */
export function sourceOf(text: string, table: QueryTableDto, column: number): ColumnSource | null {
  const name  = table.columns[column]?.name;
  if (name === undefined) return null;
  const items = selectItems(text);
  if (items.length === 0 || (items.length === 1 && items[0].expr === '*')) {
    return { field: name.startsWith('@') ? name : jvJoinKey('', name), call: null };
  }
  const named = items.filter(i => i.alias !== null ? i.alias === name : same(i.expr, name));
  const item: SelectItem | undefined = named.length === 1 ? named[0] : items.length === table.columns.length ? items[column] : undefined;
  if (!item) return keySource(text, name);
  const call = aggregateCall(item.expr);
  return { field: call ? call.field : item.expr, call };
}

/** A key grouped by that the select list leaves out stands in the table all the same. */
function keySource(text: string, name: string): ColumnSource | null {
  const { groupBy } = clausesOf(text);
  const keys = groupBy ? text.slice(groupBy.body, groupBy.end).trim() : '';
  return same(keys, name) ? { field: keys, call: null } : null;
}

/**
 * The expression a node inside a value starts from, or null when a query has no way into it: a text
 * read out of a document is no field, and a list(…) holds the values of many events.
 */
export function readableField(source: ColumnSource | null, value: unknown): string | null {
  if (!source || !source.field || source.call?.name.toLowerCase() === 'list') return null;
  const isPart = value !== null && typeof value === 'object';
  if (/^fromXml\s*\(/i.test(source.field)) return null;
  if (/^fromJson\s*\(/i.test(source.field)) return isPart ? source.field : null;
  return source.field;
}

/** A node's expression as this query selects one: in a grouped query, the way the column itself is taken. */
export function columnFor(text: string, source: ColumnSource, expr: string): string {
  if (!clausesOf(text).groupBy && !source.call) return expr;
  const call = source.call && /^(?:first|last)$/i.test(source.call.name) ? source.call.name : 'first';
  return `${call}(${expr}${source.call?.where ? ` where ${source.call.where}` : ''})`;
}
