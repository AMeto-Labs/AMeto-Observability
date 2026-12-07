import { describe, it, expect } from 'vitest';

import { metricFiltersText, parseMetricFilters, unparsedMetricFilters } from './metric-filters';

/** One spelling of a label filter for the Metrics page and a metric rule, read and written. */
describe('a metric label filter', () => {
  it('reads key=value pairs as the Metrics page does: trimmed, the first = splits, empty pairs left out', () => {
    expect(parseMetricFilters(' env = prod|staging , route=/a=b, =x, k=, ,')).toEqual({ env: 'prod|staging', route: '/a=b' });
    expect(parseMetricFilters('')).toBeUndefined();
    expect(parseMetricFilters('nothing here')).toBeUndefined();
  });

  it('names the pairs it leaves out, as they were written — not an empty one', () => {
    expect(unparsedMetricFilters(' env = prod|staging , route=/a=b, =x, k=, ,junk')).toEqual(['=x', 'k=', 'junk']);
    expect(unparsedMetricFilters('env=prod')).toEqual([]);
    expect(unparsedMetricFilters('')).toEqual([]);
  });

  it('writes it back the way it reads', () => {
    const labels = { env: 'prod|staging', route: '/a' };
    expect(metricFiltersText(labels)).toBe('env=prod|staging, route=/a');
    expect(parseMetricFilters(metricFiltersText(labels))).toEqual(labels);
    expect([metricFiltersText(null), metricFiltersText(undefined), metricFiltersText({})]).toEqual(['', '', '']);
  });
});
