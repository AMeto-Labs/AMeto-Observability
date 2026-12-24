/**
 * The identifier being typed at the end of a filter: `@service`, `Request.Path` — what the filter
 * field's suggestions are narrowed by. Shared by the field itself and the Logs page. A path that
 * starts with `@Properties` is one with its brackets, closed or not yet: `@Properties['1'].Serv`.
 */
export const PREFIX_RE =
  /@Properties(?:\['(?:[^'\\]|\\.)*'\]|\[\w+\]|\.\w+)*(?:\.|\[(?:\w*|'(?:[^'\\]|\\.)*'?))?$|[@A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*$/i;

/** Extracts the identifier-like token that ends at `caret`. */
export function currentPrefix(value: string, caret: number): string {
  const m = value.slice(0, caret).match(PREFIX_RE);
  return m ? m[0] : '';
}
