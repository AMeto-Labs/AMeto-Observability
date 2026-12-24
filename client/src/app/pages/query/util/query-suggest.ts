import { QueryField } from '../../../core/models/query.model';
import { jvLiteral } from '../../../shared/components/json-viewer/json-viewer.actions';
import { DocNode, readDocument } from '../../../shared/utils/document-tree';
import { same } from './query-source';
import { FUNCTIONS } from './query-text';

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

/** The fields every event has, first in every list. */
export const BUILT_IN: readonly QueryField[] = [
  { path: '@t',       type: 'time',  share: 1, document: null, samples: null },
  { path: '@tr',      type: 'trace', share: 1, document: null, samples: null },
  { path: '@service', type: 'text',  share: 1, document: null, samples: null },
  { path: '@l',       type: 'level', share: 1, document: null, samples: null },
  { path: '@mt',      type: 'text',  share: 1, document: null, samples: null },
  { path: '@x',       type: 'text',  share: 1, document: null, samples: null },
];

const WORDS = ['select', 'from events', 'where', 'group by', 'order by', 'limit', 'as', 'and', 'or', 'not', 'in', 'like', 'is null', 'is not null', 'desc', 'asc', 'null'];
const WHOLE_WORDS = new Set(WORDS.flatMap(w => w.split(' ')));
const MAX_ITEMS = 40;

const PATH = String.raw`((?:[^\s,'()\[\]]|\['(?:[^'\\]|\\.|'')*'\])+)`;
const IN_XPATH = new RegExp(String.raw`fromXml\(\s*${PATH}\s*,\s*('?[^']*)$`, 'i');
const IN_JSON  = new RegExp(String.raw`(fromJson\(\s*${PATH}\s*\))((?:\.|\[)[^\s,()]*)$`, 'i');
/** A name being typed, with the path before it. */
const NAME     = /(?:[@A-Za-z_\u0080-\uffff\d.]|\['(?:[^'\\]|\\.|'')*'\]|\['(?:[^'\\]|\\.|'')*'?)+$/;

export function suggest(text: string, caret: number, fields: readonly QueryField[]): Suggestions | null {
  const before = text.slice(0, caret);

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

  const typed = NAME.exec(before)?.[0] ?? '';
  if (/^\d/.test(typed)) return null;
  return offer([
    ...[...BUILT_IN, ...fields].map(f => ({ text: f.path, badge: f.document, note: f.document ? shareOf(f) : f.type })),
    ...FUNCTIONS.map(f => ({ text: `${f}(`, badge: null, note: 'function' })),
    ...WORDS.map(w => ({ text: w, badge: null, note: '' })),
  ], typed, caret - typed.length, caret);
}

const fieldOf = (fields: readonly QueryField[], path: string) =>
  fields.find(f => same(f.path, path));

export function shareOf(field: QueryField): string {
  const percent = field.share * 100;
  return `${percent > 0 && percent < 1 ? '<1' : Math.round(percent)}% of events`;
}

/** Those that start with what is typed, then those that have it somewhere; what is written out already has nothing to add. */
function offer(all: readonly Suggestion[], typed: string, start: number, end: number): Suggestions | null {
  const wanted = typed.toLowerCase();
  // A word of the language is one in any case, a property only in its own.
  const isWord = WHOLE_WORDS.has(wanted);
  const isDone = isWord || all.some(s => s.text === typed);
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
