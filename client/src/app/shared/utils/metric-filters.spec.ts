import { describe, it, expect } from 'vitest';

import { convertToParamMap } from '@angular/router';

import { groupByParam, metricFiltersText, parseMetricFilters, unparsedMetricFilters } from './metric-filters';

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

/** The keys to group by in the Metrics page's address: each whole, in a 'by' of its own. */
describe('the keys to group by in an address', () => {
  it('reads each by as one key, a comma in it too, in their order', () => {
    expect(groupByParam(convertToParamMap({ by: ['region,zone', 'route'] }))).toEqual(['region,zone', 'route']);
    expect(groupByParam(new URLSearchParams('metric=m&by=region%2Czone&by=route'))).toEqual(['region,zone', 'route']);
    expect(groupByParam(convertToParamMap({ by: 'pod' }))).toEqual(['pod']);
    expect(groupByParam(convertToParamMap({}))).toEqual([]);
  });

  it('reads the gb of an address made before by as it was written: keys joined with commas — and by first', () => {
    expect(groupByParam(convertToParamMap({ gb: 'http.route, env' }))).toEqual(['http.route', 'env']);
    expect(groupByParam(new URLSearchParams('gb=a,,b'))).toEqual(['a', 'b']);
    expect(groupByParam(convertToParamMap({ gb: 'a,b', by: 'c' }))).toEqual(['c']);
  });
});
