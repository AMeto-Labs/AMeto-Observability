import { describe, it, expect } from 'vitest';

import { AlertPreviewHistory } from '../../../core/models/alert.model';
import { ruleChart, suggestThreshold } from './rule-chart';

function history(points: { value: number | null; groups: (number | null)[] }[], groups: string[]): AlertPreviewHistory {
  const now = Date.now();
  return {
    range: '24h', stepSeconds: 600,
    points: points.map((p, i) => ({ at: new Date(now - (points.length - 1 - i) * 600_000).toISOString(), ...p })),
    groups: groups.map((label, i) => ({ id: 'g' + i, label })),
    firings: 1, firingSeconds: 600, coveredSeconds: 1800, partial: false, busy: false,
  };
}

describe('the history chart', () => {
  it('draws a line per group, the threshold, and shades the points past it', () => {
    const h = history([
      { value: 12, groups: [12, 3] },
      { value: 61, groups: [61, 4] },
      { value: null, groups: [null, null] },
    ], ['payments-api', 'checkout']);

    const c = ruleChart(h, 50, true)!;
    expect(c.series.map(s => s.label)).toEqual(['payments-api', 'checkout']);
    expect(c.series[0].d.startsWith('M')).toBe(true);
    expect(c.bands.length).toBe(1);   // the one point past 50
    expect(c.thresholdY).toBeGreaterThan(c.mt);
    expect(c.xTicks.at(-1)?.label).toBe('now');
  });

  it('draws the rule\'s own value when it has no groups, and nothing without points', () => {
    expect(ruleChart(history([{ value: 3, groups: [] }], []), 5, true)!.series.map(s => s.label)).toEqual(['value']);
    expect(ruleChart(history([], []), 5, true)).toBeNull();
    expect(ruleChart(null, 5, true)).toBeNull();
  });

  it('suggests a round threshold a little above the 95th percentile', () => {
    expect(suggestThreshold(34)).toBe(45);
    expect(suggestThreshold(7.2)).toBe(9);
    expect(suggestThreshold(1234)).toBe(1500);
    expect(suggestThreshold(0)).toBeNull();
    expect(suggestThreshold(null)).toBeNull();
  });
});
