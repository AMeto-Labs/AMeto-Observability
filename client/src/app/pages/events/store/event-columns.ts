import { EventDto } from '../../../core/models/event.model';

export const COLUMN_KEY = 'Ameto-events-columns';
export const WIDTH_KEY = 'Ameto-events-column-widths';
export type ColumnWidths = Readonly<Record<string, number>>;

export function clampWidth(id: string, width: number): number {
  const min = id === 'level' ? 38 : id === 'time' ? 88 : id === 'message' ? 100 : 52;
  return Math.min(4096, Math.max(min, Math.round(width)));
}

export function loadWidths(url: string | null): ColumnWidths {
  const widths: Record<string, number> = {};
  try {
    const data: unknown = JSON.parse(url ?? localStorage.getItem(WIDTH_KEY) ?? '{}');
    if (data && typeof data === 'object' && !Array.isArray(data)) {
      for (const [id, width] of Object.entries(data)) {
        if (validColumn(id) && typeof width === 'number' && Number.isFinite(width) && width > 0) {
          widths[id] = clampWidth(id, width);
        }
      }
    }
  } catch { /* Ignore invalid preferences. */ }
  return widths;
}

export const DEFAULT_COLUMNS: readonly string[] = ['time', 'level', 'message'];
// Phone and trace rows use a fixed layout with the service name.
const STANDARD_COLUMNS: readonly string[] = ['time', 'level', 'service', 'message'];
export const EVENT_FIELDS = [
  { id: 'time', label: 'Time' }, { id: 'level', label: 'Level' },
  { id: 'service', label: 'Service' }, { id: 'message', label: 'Message' },
  { id: 'trace', label: 'TraceId' }, { id: 'span', label: 'SpanId' },
  { id: 'id', label: 'Event ID' },
];

export function validColumn(id: string): boolean {
  return EVENT_FIELDS.some(f => f.id === id) ||
    (id.startsWith('prop:') && id.length > 5 && id.length <= 517 && !/[\x00-\x1f]/.test(id));
}

export function loadColumns(url: string | null): readonly string[] {
  try {
    const raw = url ?? localStorage.getItem(COLUMN_KEY);
    if (!raw) return DEFAULT_COLUMNS;
    const ids: unknown = JSON.parse(raw);
    if (Array.isArray(ids)) {
      const columns = [...new Set<string>(ids.filter(id => typeof id === 'string' && validColumn(id)))];
      if (columns.length) return columns;
    }
  } catch { /* Invalid shared link or unavailable storage. */ }
  return DEFAULT_COLUMNS;
}

// Decode the same dotted names, quoted keys and array indices that jvJoinKey produces.
// Compile once per column change, outside the virtual row loop.
function propertyKeys(path: string): string[] {
  const keys: string[] = [];
  const token = /(?:^|\.)([A-Za-z_@][A-Za-z0-9_@]*)|\[(\d+)\]|\['((?:[^'\\]|\\.)*)'\]/y;
  let offset = path.startsWith('@Properties[') ? '@Properties'.length : 0;
  while (offset < path.length) {
    token.lastIndex = offset;
    const match = token.exec(path);
    if (!match) return [];
    keys.push(match[1] ?? match[2] ?? match[3].replace(/\\(.)/g, '$1'));
    offset = token.lastIndex;
  }
  return keys;
}

export function columnLabel(id: string): string {
  return EVENT_FIELDS.find(f => f.id === id)?.label ?? id.slice(5);
}

export function columnLayout(ids: readonly string[]) {
  const ordered = ids.map((id, index) => ({
    headerKey: index === ids.length - 1 ? 'actions' : id,
    flex: 'var(--ev-flex-' + index + ', ' + (id === 'message' ? '1 1 0px' : '0 0 auto') + ')',
    id, label: columnLabel(id), keys: id.startsWith('prop:') ? propertyKeys(id.slice(5)) : [],
  }));
  const extra = ordered.filter(col => !STANDARD_COLUMNS.includes(col.id));
  return {
    ordered, extra, time: ids.includes('time'), level: ids.includes('level'),
    service: ids.includes('service'), message: ids.includes('message'),
  };
}

export const STANDARD_LAYOUT = columnLayout(STANDARD_COLUMNS);
export type ColumnLayout = typeof STANDARD_LAYOUT;

/** As much of a value as a cell and its title hold. The whole of it is in the event's detail. */
export const CELL_TEXT_MAX = 1000;

export function columnValue(event: EventDto, column: ColumnLayout['extra'][number]): string | number | boolean {
  if (column.id === 'trace') return event['@tr'] ?? '';
  if (column.id === 'span') return event['@sp'] ?? '';
  if (column.id === 'id') return event.id;
  if (!column.keys.length) return '';
  let value: unknown = event.props;
  for (const key of column.keys) {
    if (!value || typeof value !== 'object' || !Object.hasOwn(value, key)) return '';
    value = (value as Record<string, unknown>)[key];
  }
  if (value === undefined) return '';
  if (Array.isArray(value)) return '[' + value.length + ']';
  if (value && typeof value === 'object') return '{…}';
  if (typeof value === 'number' || typeof value === 'boolean') return value;
  const text = String(value);
  if (text.length <= CELL_TEXT_MAX) return text;
  // A character of two halves that lies across the end is left out whole.
  const last = text.charCodeAt(CELL_TEXT_MAX - 1);
  return text.slice(0, last >= 0xd800 && last <= 0xdbff ? CELL_TEXT_MAX - 1 : CELL_TEXT_MAX) + '…';
}
