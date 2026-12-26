function escapeHtml(s: string): string {
  return s
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

/**
 * Rendered-message colouring (design canvas, page "logs-fresh").
 *
 * A class names a ROLE, the same in every row: a key, a text, a number or a true/false, a null. The
 * --msg-* tokens (_theme.scss) hold the colours: the values carry the one hue of the line, a key is
 * grey italic, a null grey, and none is an amber or a red, so a value never reads as trouble.
 *
 * An object in a message is drawn in one of two ways:
 * - as the JSON it is ({@link renderMessageHtml}) — the detail, the full-message dialog, and what
 *   is copied: not a character of the text differs;
 * - as "Key value" pairs ({@link renderMessageRowHtml}) — a list row, which is one line and is
 *   scanned, not copied: no quotes, no braces, no commas.
 */
type Role = 'str' | 'num' | 'key' | 'val' | 'val-num' | 'punct' | 'null';

function span(role: Role, text: string): string {
  return `<span class="msg-${role}">${escapeHtml(text)}</span>`;
}

/** The role of a value the message itself names; {@link nested} is what an object holds. */
const scalar = (v: unknown): Role => (typeof v === 'string' ? 'str' : 'num');
const nested = (v: unknown): Role => (typeof v === 'string' ? 'val' : 'val-num');

/** Colourises an embedded JSON blob without changing it: keys lead, structure recedes. */
function renderJson(json: string): string {
  let out = '';
  let i = 0;
  const n = json.length;

  while (i < n) {
    const c = json[i];

    if (c === '{' || c === '}' || c === '[' || c === ']' || c === ':' || c === ',') {
      out += span('punct', c);
      i++;
      continue;
    }
    if (c === ' ') { out += ' '; i++; continue; }

    // Quoted string — a key when the next non-space char is ':', otherwise a value.
    if (c === '"') {
      let j = i + 1;
      while (j < n && json[j] !== '"') j += json[j] === '\\' ? 2 : 1;
      const raw = json.slice(i, j + 1);
      i = j + 1;

      let k = i;
      while (k < n && json[k] === ' ') k++;
      out += span(json[k] === ':' ? 'key' : 'val', raw);
      continue;
    }

    // Bare segment: number / bool / null.
    let j = i;
    while (j < n && '{}[]:,"'.indexOf(json[j]) < 0) j++;
    const seg = json.slice(i, j);
    i = j;
    out += span(seg.trim() === 'null' ? 'null' : 'val-num', seg);
  }
  return out;
}

/** A signature, a hash, a key longer than this is a token nobody reads in a row… */
const TOKEN_MAX = 40;
/** …so the row shows this much of it. */
const TOKEN_HEAD = 24;
/** Letters of base64 or hex with a digit among them, or a JWT. Not an address, a path, a dotted
 *  name or a sentence, in any script: those are read. A GUID (36) is under the limit. */
const TOKEN = /^(?:eyJ[\w-]+\.|(?!\/)(?=[^\d]*\d)[\w+/=-]+$)/;

function shortToken(s: string): string {
  return s.length > TOKEN_MAX && TOKEN.test(s) ? s.slice(0, TOKEN_HEAD) + '…' : s;
}

const isObject = (v: unknown): v is object => typeof v === 'object' && v !== null;

/** What an object holds, one value, as a row shows it. */
function flatValue(v: unknown, cut: boolean): string {
  if (v === null || v === undefined) return span('null', 'null');
  if (v === '') return span('punct', '""');   // a key with nothing after it would read as cut off
  return span(nested(v), typeof v === 'string' && cut ? shortToken(v) : String(v));
}

/** `a, b, c` — a list of plain values. */
function flatList(items: readonly unknown[], cut: boolean): string {
  return items.map(v => flatValue(v, cut)).join(span('punct', ',') + ' ');
}

function flatPair(path: string, value: string): string {
  return `<span class="msg-pair">${span('key', path)} ${value}</span> `;
}

/**
 * An object as "Key value" pairs, a nested field by its path: `Field.Account 000100200300`,
 * `Locales[0].Title Bonus` — the path the filter language takes.
 */
function renderFlat(obj: object, at: string, cut: boolean): string {
  const list = Array.isArray(obj);
  if (list && !obj.some(isObject)) {
    const value = obj.length ? flatList(obj, cut) : span('punct', '[]');
    return at ? flatPair(at, value) : value;
  }
  const entries = Object.entries(obj);
  if (entries.length === 0) return at ? flatPair(at, span('punct', '{}')) : span('punct', '{}');

  let out = '';
  for (const [k, v] of entries) {
    const path = list ? `${at}[${k}]` : at ? `${at}.${k}` : k;
    out += isObject(v) ? renderFlat(v, path, cut) : flatPair(path, flatValue(v, cut));
  }
  return out;
}

/** How a row draws a message: `cut` shortens long tokens, for a row that is cut off itself. */
interface FlatStyle { cut: boolean; }

/** Renders one resolved template parameter: `flat` is a list row's style, null the JSON as it is. */
function renderParam(val: unknown, flat: FlatStyle | null): string {
  if (val === null || val === undefined) return span('null', 'null');
  if (!isObject(val)) return span(scalar(val), String(val));
  return flat ? renderFlat(val, '', flat.cut).trimEnd() : renderJson(JSON.stringify(val));
}

/** The message's own words. A rule of dashes that opens it ("----- Command …") recedes. */
function literal(text: string, atStart: boolean): string {
  const rule = atStart ? /^-{2,}/.exec(text)?.[0] : undefined;
  return rule ? span('punct', rule) + escapeHtml(text.slice(rule.length)) : escapeHtml(text);
}

/** The property a hole names: without Serilog's `@` / `$` prefix and its `:000` / `,10` hints. */
function holeName(token: string): string {
  const key = token.split(':')[0].split(',')[0].trim();
  return key.startsWith('@') || key.startsWith('$') ? key.slice(1) : key;
}

function render(
  template: string | null | undefined,
  props: Record<string, unknown> | null | undefined,
  flat: FlatStyle | null,
): string {
  const tmpl = template || '';
  if (!tmpl) return '';

  let result = '';
  const tokenRegex = /\{([^}]+)\}/g;
  let lastIndex = 0;
  let match: RegExpExecArray | null;

  while ((match = tokenRegex.exec(tmpl)) !== null) {
    result += literal(tmpl.slice(lastIndex, match.index), lastIndex === 0);

    const key = holeName(match[1]);
    if (props && key in props) {
      result += renderParam(props[key], flat);
    } else {
      result += `<span class="tmpl-token">${escapeHtml(match[0])}</span>`;
    }

    lastIndex = match.index + match[0].length;
  }

  return result + literal(tmpl.slice(lastIndex), lastIndex === 0);
}

/** The message as it is: an object in it is its JSON, character for character. */
export function renderMessageHtml(
  template: string | null | undefined,
  props: Record<string, unknown> | null | undefined,
): string {
  return render(template, props, null);
}

/**
 * The message as a list row shows it: an object in it is "Key value" pairs. `cut` also shortens
 * the tokens nobody reads in a row (a signature); off for a row that shows the whole message.
 */
export function renderMessageRowHtml(
  template: string | null | undefined,
  props: Record<string, unknown> | null | undefined,
  cut = true,
): string {
  return render(template, props, { cut });
}

/**
 * The template itself, its holes drawn as the keys they are: `Capture failed for {PaymentId}`
 * (the phone's message action sheet, which names the template the actions match on; the groups).
 */
export function renderTemplateHtml(template: string | null | undefined): string {
  const tmpl = template || '';
  let result = '';
  let lastIndex = 0;
  const tokenRegex = /\{([^}]+)\}/g;
  let match: RegExpExecArray | null;
  while ((match = tokenRegex.exec(tmpl)) !== null) {
    result += literal(tmpl.slice(lastIndex, match.index), lastIndex === 0) + span('key', match[0]);
    lastIndex = match.index + match[0].length;
  }
  return result + literal(tmpl.slice(lastIndex), lastIndex === 0);
}

export function escapeHtmlExport(s: string): string {
  return escapeHtml(s);
}
