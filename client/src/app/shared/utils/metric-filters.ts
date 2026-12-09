/**
 * The Metrics page's label filter as it is written — <code>key=value, key2=a|b</code> — and back:
 * one spelling for the page and for a metric alert rule. The values are the metric engine's to
 * compare (an exact value, or <code>a|b</code> for either); nothing here reads them.
 */

/** <code>key=value, …</code> as label → value; pairs without a key or a value are left out. Undefined for none. */
export function parseMetricFilters(raw: string): Record<string, string> | undefined {
  const out: Record<string, string> = {};
  for (const pair of (raw || '').split(',')) {
    const eq = pair.indexOf('=');
    if (eq <= 0) continue;
    const k = pair.slice(0, eq).trim(), v = pair.slice(eq + 1).trim();
    if (k && v) out[k] = v;
  }
  return Object.keys(out).length ? out : undefined;
}

/** The pairs parseMetricFilters leaves out — no key, or no value — as they were written. */
export function unparsedMetricFilters(raw: string): string[] {
  return (raw || '').split(',').map(p => p.trim()).filter(p => {
    const eq = p.indexOf('=');
    return p !== '' && (eq <= 0 || !p.slice(0, eq).trim() || !p.slice(eq + 1).trim());
  });
}

/** Label → value as the Metrics page writes it: <code>key=value, key2=value2</code>. */
export function metricFiltersText(labels: Record<string, string> | null | undefined): string {
  return Object.entries(labels ?? {}).map(([k, v]) => `${k}=${v}`).join(', ');
}

/**
 * The keys to group by in the Metrics page's address — its own, and the one its alert button hands
 * the rule editor — each in a <code>by</code> of its own: a key with a comma in it, which an OTLP
 * attribute may have, comes back whole. An address made before <code>by</code> joined the keys with
 * commas in one <code>gb</code>, and is read as it was written.
 */
export function groupByParam(params: { getAll(name: string): string[]; get(name: string): string | null }): string[] {
  const by = params.getAll('by').filter(Boolean);
  if (by.length) return by;
  return (params.get('gb') ?? '').split(',').map(k => k.trim()).filter(Boolean);
}
