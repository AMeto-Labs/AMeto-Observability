import { jvJoinIndex, jvJoinKey, jvLiteral } from '../components/json-viewer/json-viewer.actions';
import { parseExactJson, writeExactJson } from './exact-json';

/**
 * A text property that holds a whole JSON or XML document, read as a tree each node of which
 * knows how the filter language reaches it: `fromXml(Body, '/Reply/ErrorCode')`,
 * `fromJson(Payload).order.amount`. The paths are the server's, so a condition made from a node
 * finds the event the node was shown in.
 */
export type DocumentFormat = 'xml' | 'json';

/** What a node offers to a filter. */
export interface DocTarget {
  /** The expression that reads the node, as a query selects it and a filter compares it. */
  readonly expr: string;
  /** The condition "the node is this" / "is not this"; for a node with children, that it is there. */
  condition(neq: boolean): string;
  /** The same asked of every element of a repeated one; null when nothing on the way repeats. */
  readonly any: ((neq: boolean) => string) | null;
}

export interface DocNode {
  /** Its own within the document: what the open / closed state is kept by. */
  readonly id: string;
  readonly name: string;
  readonly kind: 'element' | 'attribute' | 'text' | 'field' | 'item';
  /** A leaf's value as it is logged; null for a node with children. */
  readonly value: string | null;
  /** A leaf that JSON writes in quotes. */
  readonly quoted: boolean;
  /** How many children it has, in words; '' for a leaf. */
  readonly note: string;
  /** Null for what a filter cannot reach: a namespace declaration, a key no path can spell. */
  readonly target: DocTarget | null;
  children(): readonly DocNode[];
  /** What "copy" takes: a leaf's value, or the part of the document under the node. */
  source(): string;
}

export interface TextDocument {
  readonly format: DocumentFormat;
  readonly roots: readonly DocNode[];
  /** The document with line breaks; as it was logged when it has its own. */
  pretty(): string;
}

/** What the server passes over before a document, and no more: a tree of what it cannot read would find nothing. */
const LEAD = /^[ \t\r\n\ufeff]*/;

/** What a text looks like before it is read: enough to say so beside it without reading a megabyte. */
export function documentFormat(text: string): DocumentFormat | null {
  const start = LEAD.exec(text)![0].length;
  const head  = text.slice(start, start + 64);
  if (/^<(?:[A-Za-z_]|\?xml\s|!--|!DOCTYPE\s)/.test(head)) return 'xml';
  return /^(?:\{\s*["}]|\[\s*[[{"\]\d-])/.test(head) ? 'json' : null;
}

/** The document a property's text holds, or null: not a whole one, or one with nothing in it to open. */
export function readDocument(text: string, path: string): TextDocument | null {
  switch (documentFormat(text)) {
    case 'xml':  return readXml(text, path);
    case 'json': return readJson(text, path);
    default:     return null;
  }
}

const NONE: readonly DocNode[] = [];

function once<T>(make: () => T): () => T {
  let made: { value: T } | null = null;
  return () => (made ??= { value: make() }).value;
}

const counted = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

// ── JSON ─────────────────────────────────────────────────────────────────────

function readJson(text: string, path: string): TextDocument | null {
  let value: unknown;
  try { value = parseExactJson(text); } catch { return null; }
  if (!hasFields(value)) return null;
  return {
    format: 'json',
    roots:  jsonChildren(value, `fromJson(${path})`),
    pretty: once(() => /\n/.test(text.trim()) ? text : orAsItIs(text, () => writeExactJson(value, 2))),
  };
}

/** A document nested deeper than the stack goes stays on the line it was logged on. */
function orAsItIs(text: string, make: () => string): string {
  try { return make(); } catch { return text; }
}

/** A part of an event that is an object or a list already, as {@link readDocument} has one written as text. */
export function documentOf(value: unknown, expr: string): TextDocument | null {
  if (!hasFields(value)) return null;
  return { format: 'json', roots: jsonChildren(value, expr), pretty: once(() => writeExactJson(value, 2)) };
}

/** An object or an array with something in it; a {@link JsonDigits} is a number, not an object. */
function hasFields(v: unknown): v is Record<string, unknown> | unknown[] {
  if (v === null || typeof v !== 'object') return false;
  return Array.isArray(v) ? v.length > 0 : Object.getPrototypeOf(v) === Object.prototype && Object.keys(v).length > 0;
}

function jsonChildren(value: Record<string, unknown> | unknown[], expr: string): readonly DocNode[] {
  return Array.isArray(value)
    ? value.map((v, i) => jsonNode(String(i), 'item', v, jvJoinIndex(expr, i)))
    : Object.entries(value).map(([k, v]) => jsonNode(k, 'field', v, jvJoinKey(expr, k)));
}

function jsonNode(name: string, kind: 'field' | 'item', value: unknown, expr: string): DocNode {
  if (hasFields(value)) {
    return {
      id: expr, name, kind, value: null, quoted: false,
      note: Array.isArray(value) ? counted(value.length, 'item', 'items') : counted(Object.keys(value).length, 'field', 'fields'),
      target: { expr, condition: neq => `${neq ? 'not ' : ''}has(${expr})`, any: null },
      children: once(() => jsonChildren(value, expr)),
      source: () => writeExactJson(value, 2),
    };
  }
  const empty = value !== null && typeof value === 'object' && (Array.isArray(value) || Object.getPrototypeOf(value) === Object.prototype);
  const shown = empty ? (Array.isArray(value) ? '[]' : '{}') : String(value);
  // Digits past what a double holds are written as they are: the server reads them whole.
  const literal = typeof value === 'object' && value !== null ? shown : jvLiteral(value);
  return {
    id: expr, name, kind, value: shown, quoted: typeof value === 'string', note: '',
    target: {
      expr,
      condition: empty ? neq => `${neq ? 'not ' : ''}has(${expr})` : neq => `${expr} ${neq ? '<>' : '='} ${literal}`,
      any: null,   // a fromJson() path takes no [%]
    },
    children: () => NONE,
    source:   () => shown,
  };
}

// ── XML ──────────────────────────────────────────────────────────────────────

const XMLNS = 'http://www.w3.org/2000/xmlns/';

function readXml(text: string, path: string): TextDocument | null {
  // An entity declared in the document is one the server does not expand: nothing it stands in would be found.
  if (/<!ENTITY\s/.test(text)) return null;
  const doc = new DOMParser().parseFromString(text.replace(LEAD, ''), 'application/xml');
  if (doc.getElementsByTagName('parsererror').length > 0 && !/<parsererror[\s>]/.test(text)) return null;
  const root = doc.documentElement;
  if (!root) return null;
  return {
    format: 'xml',
    roots:  [elementNode(root, path, `/${stepOf(root)}`, `/${stepOf(root)}`)],
    pretty: once(() => /\n/.test(text.trim()) ? text : orAsItIs(text, () => prettyXml(doc))),
  };
}

/**
 * A name as XPath tests it here: a filter's XPath has no prefixes, so a name in a namespace goes by its local part — and
 * by the namespace too where another of that local part stands `beside` it.
 */
function stepOf(node: Element | Attr, beside: readonly (Element | Attr)[] = []): string {
  const at  = node.nodeType === Node.ATTRIBUTE_NODE ? '@' : '';
  const uri = node.namespaceURI;
  if (!uri) return `${at}${node.localName}`;
  const quote = uri.includes('"') ? "'" : '"';
  const own   = beside.some(b => b.localName === node.localName && b.namespaceURI !== uri) ? ` and namespace-uri()=${quote}${uri}${quote}` : '';
  return `${at}*[local-name()="${node.localName}"${own}]`;
}

/**
 * @param xpath The one path to this element, `[n]` wherever its name repeats beside it.
 * @param every The same without the numbers.
 */
function elementNode(el: Element, property: string, xpath: string, every: string): DocNode {
  const attributes = Array.from(el.attributes);
  if (el.children.length === 0 && attributes.length === 0) {
    return leaf(el.nodeName, 'element', textOf(el), property, xpath, every, xpath);
  }
  const children = once(() => elementChildren(el, attributes, property, xpath, every));
  const expr     = fromXml(property, xpath);
  const there    = fromXml(property, `count(${xpath})`);
  return {
    id: xpath, name: el.nodeName, kind: 'element', value: null, quoted: false,
    get note() { return elementNote(el, attributes); },
    target: { expr, condition: neq => `${there} ${neq ? '= 0' : '> 0'}`, any: null },
    children,
    source: () => new XMLSerializer().serializeToString(el),
  };
}

function elementNote(el: Element, attributes: Attr[]): string {
  const elements = el.children.length;
  // `<Rows>` of nothing but `<Row>`s says what repeats.
  if (elements > 1 && attributes.length === 0) {
    const first = el.children[0].nodeName;
    if (Array.from(el.children).every(c => c.nodeName === first)) return `${elements} × ${first}`;
  }
  return counted(attributes.length + elements + texts(el).filter(t => t.text.trim()).length, 'item', 'items');
}

function elementChildren(el: Element, attributes: Attr[], property: string, xpath: string, every: string): readonly DocNode[] {
  const nodes: DocNode[] = [];
  for (const a of attributes) {
    const step = `/${stepOf(a, attributes)}`;
    const node = leaf(`@${a.name}`, 'attribute', a.value, property, xpath + step, every + step, xpath + step);
    // XPath has no attribute for a namespace declaration.
    nodes.push(a.namespaceURI === XMLNS ? { ...node, target: null, id: `${xpath}/@${a.name}` } : node);
  }

  const elements = Array.from(el.children);
  if (elements.length === 0) {
    const text = textOf(el);
    if (text.trim()) nodes.push(leaf('#text', 'text', text, property, xpath, every, `${xpath}/text()`));
    return nodes;
  }

  const total = new Map<string, number>();
  const steps = new Map(elements.map(c => [c as ChildNode, stepOf(c, elements)]));
  for (const step of steps.values()) total.set(step, (total.get(step) ?? 0) + 1);
  const seen = new Map<string, number>();
  const runs = new Map(texts(el).map(t => [t.first, t]));
  for (const c of Array.from(el.childNodes)) {
    if (c.nodeType === Node.ELEMENT_NODE) {
      const step = steps.get(c)!;
      const n    = (seen.get(step) ?? 0) + 1;
      seen.set(step, n);
      const repeats = (total.get(step) ?? 0) > 1;
      const child   = elementNode(c as Element, property, `${xpath}/${step}${repeats ? `[${n}]` : ''}`, `${every}/${step}`);
      nodes.push(repeats ? { ...child, name: `${child.name} [${n}]`, note: child.note } : child);
      continue;
    }
    const run = runs.get(c);
    if (run?.text.trim()) {
      const step = `/text()[${run.at}]`;
      nodes.push(leaf('#text', 'text', run.text, property, xpath + step, `${every}/text()`, xpath + step));
    }
  }
  return nodes;
}

/** White space alone is no text to the server, unless the document says it is. */
function isLeftOut(c: ChildNode, el: Element): boolean {
  if (c.nodeType !== Node.TEXT_NODE || /[^ \t\r\n]/.test(c.nodeValue ?? '')) return false;
  for (let e: Element | null = el; e; e = e.parentElement) {
    const space = e.getAttribute('xml:space');
    if (space) return space !== 'preserve';
  }
  return true;
}

/** The value of an element that has no elements in it. */
const textOf = (el: Element) => texts(el).map(t => t.text).join('');

/** The text nodes of an element as XPath counts them: a CDATA section is one with the text beside it. */
function texts(el: Element): { first: ChildNode; text: string; at: number }[] {
  const runs: { first: ChildNode; text: string; at: number }[] = [];
  let last: { first: ChildNode; text: string; at: number } | null = null;
  for (const c of Array.from(el.childNodes)) {
    if (isLeftOut(c, el)) continue;
    if (c.nodeType === Node.TEXT_NODE || c.nodeType === Node.CDATA_SECTION_NODE) {
      if (last) { last.text += c.nodeValue ?? ''; continue; }
      runs.push(last = { first: c, text: c.nodeValue ?? '', at: runs.length + 1 });
    } else {
      last = null;
    }
  }
  return runs;
}

function leaf(
  name: string, kind: DocNode['kind'], value: string, property: string, xpath: string, every: string, id: string,
): DocNode {
  const expr = fromXml(property, xpath);
  return {
    id, name, kind, value, quoted: false, note: '',
    target: {
      expr,
      condition: neq => `${expr} ${neq ? '<>' : '='} ${jvLiteral(value)}`,
      // An XPath text stands in one kind of quotes, with no way to write the other inside it.
      any: every !== xpath && !value.includes('"')
        ? neq => `${fromXml(property, `count(${every}[.${neq ? '!=' : '='}"${value}"])`)} > 0`
        : null,
    },
    children: () => NONE,
    source:   () => value,
  };
}

const fromXml = (property: string, xpath: string) => `fromXml(${property}, ${jvLiteral(xpath)})`;

function prettyXml(doc: Document): string {
  const writer = new XMLSerializer();
  const lines: string[] = [];
  const write = (node: ChildNode, indent: string): void => {
    if (node.nodeType === Node.TEXT_NODE && !(node.nodeValue ?? '').trim()) return;
    const whole = writer.serializeToString(node);
    // Only elements are taken apart, and only those whose own text a line break would not change.
    if (node.nodeType !== Node.ELEMENT_NODE || (node as Element).children.length === 0
        || texts(node as Element).some(t => t.text.trim())) {
      lines.push(indent + whole);
      return;
    }
    const shell = writer.serializeToString((node as Element).cloneNode(false)).replace(/\s*\/>$|><\/[^>]*>$/, '>');
    lines.push(indent + shell);
    for (const c of Array.from(node.childNodes)) write(c, indent + '  ');
    lines.push(`${indent}</${node.nodeName}>`);
  };
  for (const c of Array.from(doc.childNodes)) write(c, '');
  return lines.join('\n');
}

// ── A property that may hold one ─────────────────────────────────────────────

/** Past this many characters the tree is made when it is asked for, so that an event opens at once. */
export const LARGE_DOCUMENT = 256 * 1024;

/**
 * What a text property turned out to be: a whole document, one too large to read unasked, or one
 * that starts as a document and breaks off — which is worth a word, where text that merely starts
 * with a bracket is not.
 */
export type PropDocument =
  | { readonly state: 'whole'; readonly format: DocumentFormat; readonly document: TextDocument }
  | { readonly state: 'large'; readonly format: DocumentFormat }
  | { readonly state: 'broken'; readonly format: DocumentFormat };

export function propDocument(value: unknown, path: string): PropDocument | null {
  if (typeof value !== 'string') return null;
  const format = documentFormat(value);
  if (!format) return null;
  if (value.length > LARGE_DOCUMENT) return { state: 'large', format };
  const document = readDocument(value, path);
  if (document) return { state: 'whole', format, document };
  return looksMeant(value, format) ? { state: 'broken', format } : null;
}

/** Whether a text that is no whole document was plainly meant to be one. */
function looksMeant(text: string, format: DocumentFormat): boolean {
  return format === 'xml'
    ? /^\s*<(?:\?xml\s|[A-Za-z_][\w:.-]*(?:\s[^<>]*)?>)/.test(text.slice(0, 512))
    : /^\s*\[?\s*\{\s*"[^"]*"\s*:/.test(text.slice(0, 512));
}
