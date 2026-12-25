import { QueryField, QuerySourceName } from '../../../core/models/query.model';
import { jvLiteral } from '../../../shared/components/json-viewer/json-viewer.actions';
import { DocNode, readDocument } from '../../../shared/utils/document-tree';
import { bare, same } from './query-source';
import { FUNCTIONS, selectItems, sourcesAt, tokenize } from './query-text';

/** The fields there are to ask for, by what has them; null for what the reader may not see. */
export type KnownFields = Readonly<Record<QuerySourceName, readonly QueryField[] | null>>;

export interface Suggestion {
  readonly text: string;
  readonly badge: 'xml' | 'json' | null;
  /** On the right: a type, how many events have it, or a value seen there. */
  readonly note: string;
}

/** What to offer at the caret, and the piece of the text a pick takes the place of. */
export interface Suggestions {
  readonly start: number;
  readonly end: number;
  readonly items: readonly Suggestion[];
  /** Whether what is typed may stand as it is, so that Enter is a line break and not a pick. */
  readonly done: boolean;
}

const own = (path: string, type: QueryField['type']): QueryField => ({ path, type, share: 1, document: null, samples: null });
const T = own('@t', 'time'), TR = own('@tr', 'trace'), SP = own('@sp', 'span'), SERVICE = own('@service', 'text');

/** The fields every event has, and those every span has: first in every list. */
const BUILT_IN: Readonly<Record<QuerySourceName, readonly QueryField[]>> = {
  events: [T, TR, SERVICE, own('@l', 'level'), own('@mt', 'text'), own('@x', 'text')],
  spans:  [T, TR, SERVICE, own('@name', 'text'), own('@duration', 'ms'), own('@status', 'status'), own('@kind', 'text'), SP, own('@parent', 'span')],
};

const SOURCES: readonly QuerySourceName[] = ['events', 'spans'];

const WORDS = ['select', 'where', 'group by', 'order by', 'limit', 'as', 'and', 'or', 'not', 'in', 'like', 'is null', 'is not null', 'desc', 'asc', 'null'];
const WHOLE_WORDS = new Set([...WORDS.flatMap(w => w.split(' ')), 'from', ...SOURCES]);
const MAX_ITEMS = 40;

const PATH = String.raw`((?:[^\s,'()\[\]]|\['(?:[^'\\]|\\.|'')*'\])+)`;
const IN_XPATH = new RegExp(String.raw`fromXml\(\s*${PATH}\s*,\s*('?[^']*)$`, 'i');
const IN_JSON  = new RegExp(String.raw`(fromJson\(\s*${PATH}\s*\))((?:\.|\[)[^\s,()]*)$`, 'i');
/** After `from`, and after a source and its comma. */
const IN_FROM  = /(?:^|[\s)*\]'])from\s+((?:\w+\s*,\s*)*)(\w*)$/i;
/** A name being typed, with the path before it. */
const NAME     = /(?:[@A-Za-z_\u0080-\uffff\d.]|\['(?:[^'\\]|\\.|'')*'\]|\['(?:[^'\\]|\\.|'')*'?)+$/;

/** What a query reads: what it names, and where it names nothing the events, or all that its reader may see. */
export const readBy = (named: readonly QuerySourceName[], known: KnownFields): readonly QuerySourceName[] =>
  named.length ? named : [known.events ? 'events' : 'spans'];

/** The fields of what is read, those of every row first; a name that both sources have is one field, however each spells it. */
export function fieldsOf(known: KnownFields, read: readonly QuerySourceName[]): { readonly own: readonly QueryField[]; readonly logged: readonly QueryField[] } {
  const once = (all: readonly QueryField[]) => {
    const names = new Set<string>();
    return read.length < 2 ? all : all.filter(f => !names.has(bare(f.path)) && names.add(bare(f.path)));
  };
  return { own: once(read.flatMap(s => BUILT_IN[s])), logged: once(read.flatMap(s => known[s] ?? [])) };
}

export function suggest(text: string, caret: number, known: KnownFields): Suggestions | null {
  const before = text.slice(0, caret);
  // As the text will be with a name at the caret: in `Body.| from spans` the word after the dot is not its last part.
  const whole = /[\w@\u0080-\uffff]$/.test(before) ? text : `${before}x ${text.slice(caret)}`;
  const { own, logged: fields } = fieldsOf(known, readBy(sourcesAt(whole, caret), known));

  const xpath = IN_XPATH.exec(before);
  if (xpath) {
    const typed = xpath[2];
    const field = fieldOf(fields, xpath[1]);
    // The quote that closes the path is a part of what the pick replaces.
    const end   = typed.startsWith("'") && text[caret] === "'" ? caret + 1 : caret;
    return field?.document === 'xml' ? offer(pathsOf(field), typed, caret - typed.length, end) : null;
  }
  const json = IN_JSON.exec(before);
  if (json) {
    const field = fieldOf(fields, json[2]);
    return field?.document === 'json' ? offer(pathsOf(field), json[3], caret - json[3].length, caret) : null;
  }
  // A name after `as` is the writer's own.
  if (insideString(before) || /(?:^|[\s)\]'])as\s+[^\s,()]*$/i.test(before)) return null;

  const seen = SOURCES.filter(s => known[s]);
  const from = IN_FROM.exec(before);
  if (from && isFrom(before, from.index + from[0].search(/from/i))) {
    const named = from[1].toLowerCase().split(/[\s,]+/);
    return offer(seen.filter(s => !named.includes(s)).map(s => ({ text: s, badge: null, note: '' })), from[2], caret - from[2].length, caret);
  }

  const typed = NAME.exec(before)?.[0] ?? '';
  if (/^\d/.test(typed)) return null;
  // A column by its name, as in `order by p95`, is written out though a function is called so too.
  const isColumn = selectItems(text).some(i => i.alias === typed);
  return offer([
    ...[...own, ...fields].map(f => ({ text: f.path, badge: f.document, note: f.document ? shareOf(f) : f.type })),
    ...FUNCTIONS.map(f => ({ text: `${f}(`, badge: null, note: 'function' })),
    ...[WORDS[0], ...seen.map(s => `from ${s}`), ...WORDS.slice(1)].map(w => ({ text: w, badge: null, note: '' })),
  ], typed, caret - typed.length, caret, isColumn);
}

/** Whether the word there opens the clause: a property may be called From. */
const isFrom = (text: string, at: number) => tokenize(text).find(t => t.at === at)?.kind === 'keyword';

const fieldOf = (fields: readonly QueryField[], path: string) =>
  fields.find(f => same(f.path, path));

export function shareOf(field: QueryField): string {
  const percent = field.share * 100;
  return `${percent > 0 && percent < 1 ? '<1' : Math.round(percent)}% of ${field.of ?? 'events'}`;
}

/** Those that start with what is typed, then those that have it somewhere; what is written out already has nothing to add. */
function offer(all: readonly Suggestion[], typed: string, start: number, end: number, isWritten = false): Suggestions | null {
  const wanted = typed.toLowerCase();
  // A word of the language is one in any case, a property only in its own.
  const isWord = WHOLE_WORDS.has(wanted);
  const isDone = isWritten || isWord || all.some(s => s.text === typed);
  const starts = all.filter(s => s.text.toLowerCase().startsWith(wanted) && s.text !== typed && !(isWord && s.text === wanted));
  const has    = wanted.length > 1 ? all.filter(s => !s.text.toLowerCase().startsWith(wanted) && s.text.toLowerCase().includes(wanted.replace(/^'/, ''))) : [];
  const items  = [...starts, ...has].slice(0, MAX_ITEMS);
  return items.length === 0 ? null : { start, end, items, done: isDone || starts.length === 0 };
}

function insideString(before: string): boolean {
  let open = false;
  for (let i = 0; i < before.length; i++) {
    if (open && before[i] === '\\') i++;
    else if (before[i] === "'") open = !open;
  }
  // ['1 is a name being typed, not a text.
  return open && !/\['[^']*$/.test(before);
}

const MAX_PATHS  = 200;
const MAX_VALUES = 3;
const PATHS = new WeakMap<QueryField, readonly Suggestion[]>();

/** The paths in a field's sample documents, each with what was found there. Read once, when first asked for. */
export function pathsOf(field: QueryField): readonly Suggestion[] {
  let paths = PATHS.get(field);
  if (!paths) PATHS.set(field, paths = readPaths(field));
  return paths;
}

function readPaths(field: QueryField): readonly Suggestion[] {
  const found = new Map<string, string[]>();
  const walk = (nodes: readonly DocNode[]): void => {
    for (const node of nodes) {
      if (found.size >= MAX_PATHS) return;
      const at = node.target && inside(node.target.expr, field);
      if (at) {
        const values = found.get(at) ?? [];
        if (node.value !== null && node.value.trim() && values.length < MAX_VALUES && !values.includes(node.value)) values.push(node.value);
        found.set(at, values);
      }
      walk(node.children());
    }
  };
  for (const sample of field.samples ?? []) {
    const document = readDocument(sample, field.path);
    if (document?.format === field.document) walk(document.roots);
  }
  return [...found].map(([text, values]) => ({
    text, badge: null,
    note: values.length === 0 ? '' : values.map(v => v.length > 24 ? `${v.slice(0, 23)}…` : v).join(', '),
  }));
}

/** The part of a node's expression that is a path in the document: `'/Reply/ErrorCode'`, `.order.amount`. */
function inside(expr: string, field: QueryField): string | null {
  const [head, tail] = field.document === 'xml' ? [`fromXml(${field.path}, `, ')'] : [`fromJson(${field.path})`, ''];
  if (!expr.startsWith(head) || !expr.endsWith(tail)) return null;
  const path = expr.slice(head.length, expr.length - tail.length);
  // One of many that repeat: the first is what a path without the number reads.
  return field.document === 'xml' && /\[[1-9]\d*\]/.test(path) ? jvLiteral(withoutNumbers(path)) : path;
}

const withoutNumbers = (literal: string) => literal.slice(1, -1).replace(/''/g, "'").replace(/\\\\/g, '\\').replace(/\[[1-9]\d*\]/g, '');
