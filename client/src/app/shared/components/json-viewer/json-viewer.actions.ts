import { Injectable } from '@angular/core';
import { Subject } from 'rxjs';

import type { DocTarget } from '../../utils/document-tree';
import filterWords from '../../utils/filter-words.json';

export interface JvMenuRequest {
  /** Full filter-language path, e.g. "items[0].Id" or "Payload.Customer". */
  path: string;
  /** Raw value at the path — used to build equality literals for leaves. */
  rawValue: unknown;
  /** True for object/array nodes (→ `has(...)`); false for leaves (→ equality). */
  isContainer: boolean;
  /** Viewport coordinates of the click, for positioning the menu. */
  x: number;
  y: number;
  /** The menu button that was clicked — the menu anchors to it when given. */
  origin?: Element;
  /** A node inside a document: `path` is the expression that reads it, `rawValue` its text, and
   *  the target writes its conditions — null for a node no filter reaches. */
  doc?: { target: DocTarget | null };
}

/**
 * Bridges the recursive `<app-json-viewer>` tree to its host component's
 * context menu. Provided *per host* (e.g. each event-row) so every row owns its
 * own channel; nested viewers resolve the same instance through the element
 * injector. Optional — a viewer used without a provider simply hides its menu.
 */
@Injectable()
export class JsonViewerActions {
  readonly menu = new Subject<JvMenuRequest>();
  open(req: JvMenuRequest): void { this.menu.next(req); }

  /** A document to show whole, in the host's full-value window. */
  readonly full = new Subject<{ path: string; text: string }>();
  showFull(path: string, text: string): void { this.full.next({ path, text }); }
}

/** Safe identifier as accepted by the server-side filter lexer (letter/digit/_/@). */
const IDENT_RE = /^[A-Za-z_@][A-Za-z0-9_@]*$/;
/** The words the lexer keeps for itself, in any case; `FilterWordsTests` holds the file to its table. */
const OWN_WORDS = new Set(filterWords.words.map(w => w.toLowerCase()));

/**
 * Appends an object key to a path, using bracket notation when the key is not a
 * bare identifier: `jvJoinKey('Headers', 'Api-Id')` → `Headers['Api-Id']`. A property
 * whose own name is not one is said by name, `@Properties['1']`: a path that began with a
 * bracket read like a list with no name. A word of the language is a name only as a part of
 * one, as in `Order.length`: alone, or after a bracket, it needs brackets of its own.
 */
export function jvJoinKey(prefix: string, key: string): string {
  const word    = key.toLowerCase();
  const isPart  = prefix !== '' && !/[\])]$/.test(prefix);
  const isTaken = !isPart && (OWN_WORDS.has(word) || (!prefix && word === '@properties'));
  if (IDENT_RE.test(key) && !isTaken) return prefix ? `${prefix}.${key}` : key;
  return `${prefix || '@Properties'}['${key.replace(/[\\']/g, '\\$&')}']`;
}

/** Appends an array index: `jvJoinIndex('items', 0)` → `items[0]`. */
export function jvJoinIndex(prefix: string, index: number): string {
  return `${prefix}[${index}]`;
}

/** Converts a raw leaf value into a filter-language literal: a quote doubled, a backslash escaped, as the lexer reads them. */
export function jvLiteral(v: unknown): string {
  if (v === null || v === undefined) return 'null';
  if (typeof v === 'number') return plainNumber(v);
  if (typeof v === 'boolean') return String(v);
  return `'${String(v).replace(/\\/g, '\\\\').replace(/'/g, "''")}'`;
}

/** A number without the exponent `String` gives a very large or a very small one: the lexer reads none. */
function plainNumber(n: number): string {
  const m = /^(-?)(\d)(?:\.(\d+))?e([+-]\d+)$/.exec(String(n));
  if (!m) return String(n);
  const [, sign, head, rest = '', power] = m;
  const digits = head + rest;
  const point  = 1 + Number(power);
  return sign + (point <= 0 ? `0.${'0'.repeat(-point)}${digits}` : `${digits.padEnd(point, '0')}.0`);
}

/**
 * If `path` contains concrete array indices, returns the wildcard form that
 * matches *any* element: `items[0].id` → `items[%].id`. Returns `null` when the
 * path has no array index (so callers can hide the "any element" action).
 */
export function jvWildcard(path: string): string | null {
  return /\[\d+\]/.test(path) ? path.replace(/\[\d+\]/g, '[%]') : null;
}
