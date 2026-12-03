import { describe, it, expect } from 'vitest';

import { metricFiltersText, parseMetricFilters } from './metric-filters';

/** One spelling of a label filter for the Metrics page and a metric rule, read and written. */
describe('a metric label filter', () => {
  it('reads key=value pairs as the Metrics page does: trimmed, the first = splits, empty pairs left out', () => {
    expect(parseMetricFilters(' env = prod|staging , route=/a=b, =x, k=, ,')).toEqual({ env: 'prod|staging', route: '/a=b' });
    expect(parseMetricFilters('')).toBeUndefined();
    expect(parseMetricFilters('nothing here')).toBeUndefined();
  });

  it('writes it back the way it reads', () => {
    const labels = { env: 'prod|staging', route: '/a' };
    expect(metricFiltersText(labels)).toBe('env=prod|staging, route=/a');
    expect(parseMetricFilters(metricFiltersText(labels))).toEqual(labels);
    expect([metricFiltersText(null), metricFiltersText(undefined), metricFiltersText({})]).toEqual(['', '', '']);
  });
});
