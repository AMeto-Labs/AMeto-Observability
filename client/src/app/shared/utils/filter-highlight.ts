export type Dialect = 'logs' | 'traceql' | 'metrics';
type Kind = 'clause' | 'keyword' | 'function' | 'name' | 'number' | 'literal' | 'string' | 'mark' | 'space';
export interface Part { text: string; kind: Kind; }

// Consume quoted text first, even while the closing quote is still being typed.
const words = /'(?:[^'\\]|\\[\s\S]|'')*'?|"(?:[^"\\]|\\[\s\S]|"")*"?|\s+|event:name\b|[@.\p{L}_][\p{L}\p{N}_.@]*|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?(?:ns|us|µs|ms|s|m|h)?\b|&&|\|\||<>|!=|<=|>=|\^=|=~|!~|[\s\S]/giu;
const metricParts = /[=,|·]|[^=,|·]+/g;
const numeric = /^[+-]?\d+(?:\.\d+)?(?:e[+-]?\d+)?$/i;

function metricTokens(text: string): Part[] {
  const parts: Part[] = [];
  let value = false;
  let section = 0;
  for (const [raw] of text.matchAll(metricParts)) {
    if (/^[=,|·]$/.test(raw)) {
      value = raw === '=' || raw === '|';
      if (raw === '·') section++;
      parts.push({ text: raw, kind: raw === '|' ? 'keyword' : 'mark' });
    } else if (section === 1) {
      parts.push({ text: raw, kind: 'function' });
    } else if (section > 1 && !value && /^\s*group by\s/i.test(raw)) {
      const split = raw.toLowerCase().indexOf('group by') + 8;
      parts.push({ text: raw.slice(0, split), kind: 'clause' }, { text: raw.slice(split), kind: 'name' });
    } else {
      const token = raw.trim();
      const kind = !value ? 'name' : numeric.test(token) ? 'number' :
        /^(true|false)$/i.test(token) ? 'literal' : 'string';
      parts.push({ text: raw, kind });
    }
  }
  return parts;
}

function classify(word: string, dialect: Dialect, next: string): Kind {
  if (/^\s/.test(word)) return 'space';
  if (/^['"]/.test(word)) return 'string';
  if (/^\d/.test(word)) return 'number';
  if (/^(true|false|null|nil)$/i.test(word)) return 'literal';
  if (dialect === 'traceql') {
    if (/^(event:name|event\.name|statusMessage|status|duration|name|service|service\.name|span\.name|kind|nestedSetParent)$/i.test(word)) return 'clause';
    if (/^(error|ok|unset|server|client|producer|consumer|internal|unspecified)$/i.test(word)) return 'literal';
    if (word === '&&' || word === '||') return 'keyword';
  } else {
    if (/^(select|from|where|group|by|order|limit|having)$/i.test(word)) return 'clause';
    if (/^(and|or|not|like|in|is|as|asc|desc)$/i.test(word)) return 'keyword';
  }
  if (/^[@.\p{L}_]/u.test(word)) return next === '(' ? 'function' : 'name';
  return 'mark';
}

export function expressionParts(text: string, dialect: Dialect): Part[] {
  if (dialect === 'metrics') return metricTokens(text);
  const tokens = text.match(words) ?? [];
  return tokens.map((word, i) => ({
    text: word,
    kind: classify(word, dialect, tokens[i + 1]?.trim() || tokens[i + 2] || ''),
  }));
}
