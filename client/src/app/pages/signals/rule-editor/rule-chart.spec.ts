import { describe, it, expect } from 'vitest';

import { AlertPreviewHistory } from '../../../core/models/alert.model';
import { pastThreshold, ruleChart, suggestThreshold } from './rule-chart';

function history(points: { value: number | null; groups: (number | null)[] }[], groups: string[]): AlertPreviewHistory {
  const now = Date.now();
  return {
    range: '24h', stepSeconds: 600,
    points: points.map((p, i) => ({ at: new Date(now - (points.length - 1 - i) * 600_000).toISOString(), ...p })),
    groups: groups.map((label, i) => ({ id: 'g' + i, label })),
    firings: 1, firingSeconds: 600, coveredSeconds: 1800, partial: false, busy: false,
  };
}

/** The plot area the chart draws in: x from 40 to 488, y from 6 (top) to 152 (bottom). */
const LEFT = 40, RIGHT = 488, TOP = 6, BOTTOM = 152;

describe('the history chart', () => {
  it('draws a line per group through the points it was given, the threshold, and shades the points past it', () => {
    const h = history([
      { value: 12, groups: [12, 3] },
      { value: 61, groups: [61, 4] },
      { value: null, groups: [null, null] },
    ], ['payments-api', 'checkout']);

    const c = ruleChart(h, 50, 'GreaterOrEqual')!;
    expect(c.series.map(s => s.label)).toEqual(['payments-api', 'checkout']);
    // Axis 0…100 (61 and the threshold, a tenth more, rounded up): 12 at 88 % down, 61 at 39 %.
    expect(c.yTicks.map(t => t.label)).toEqual(['0', '50', '100']);
    expect(c.series[0].d).toBe(`M${LEFT.toFixed(1)},${(TOP + 146 * 0.88).toFixed(1)}L264.0,${(TOP + 146 * 0.39).toFixed(1)}`);
    expect(c.thresholdY).toBe(+(TOP + 146 * 0.5).toFixed(1));
    expect(c.bands).toEqual([{ x: 152, w: 224 }]);   // the middle point, half a step either side
    expect(c.xTicks.map(t => t.label).at(-1)).toBe('now');
  });

  it('shades by the rule\'s own comparison: at the threshold is past it for ≥, not for >', () => {
    const h = history([{ value: 5, groups: [] }, { value: 5, groups: [] }, { value: 5, groups: [] }], []);
    expect(ruleChart(h, 5, 'GreaterOrEqual')!.bands.length).toBe(3);
    expect(ruleChart(h, 5, 'GreaterThan')!.bands.length).toBe(0);
    expect(ruleChart(h, 5, 'LessThan')!.bands.length).toBe(0);
    expect(ruleChart(h, 5, 'LessOrEqual')!.bands.length).toBe(3);
    expect([pastThreshold(5, 'GreaterThan', 5), pastThreshold(5.0001, 'GreaterThan', 5)]).toEqual([false, true]);
  });

  it('draws a measure under 1 at its own scale, not pressed flat against an axis that ends at 1', () => {
    const h = history([{ value: 0.002, groups: [] }, { value: 0.006, groups: [] }], []);
    const c = ruleChart(h, 0.005, 'GreaterThan')!;
    expect(c.yTicks.map(t => t.label)).toEqual(['0', '0.005', '0.01']);
    expect(c.thresholdY).toBe(+(TOP + 146 * 0.5).toFixed(1));
    expect(c.bands.length).toBe(1);
  });

  it('takes values below 0 into the axis, 0 among the ticks', () => {
    const h = history([{ value: -4, groups: [] }, { value: 3, groups: [] }], []);
    const c = ruleChart(h, 0, 'LessThan')!;
    expect(c.yTicks.map(t => t.label)).toEqual(['-5', '0', '5']);
    expect(c.series[0].d).toBe(`M${LEFT.toFixed(1)},${(TOP + 146 * 0.9).toFixed(1)}L${RIGHT.toFixed(1)},${(TOP + 146 * 0.2).toFixed(1)}`);
    expect(c.bands.length).toBe(1);
  });

  it('labels two points once each, and one point as now', () => {
    const two = ruleChart(history([{ value: 1, groups: [] }, { value: 2, groups: [] }], []), 5, 'GreaterThan')!;
    expect(two.xTicks.length).toBe(2);
    expect(two.xTicks[1].label).toBe('now');
    const one = ruleChart(history([{ value: 3, groups: [] }], []), 5, 'GreaterThan')!;
    expect(one.series.map(s => s.label)).toEqual(['value']);
    expect(one.xTicks.map(t => t.label)).toEqual(['now']);
    expect(one.series[0].d.startsWith(`M${RIGHT.toFixed(1)},`)).toBe(true);
  });

  it('draws nothing without points', () => {
    expect(ruleChart(history([], []), 5, 'GreaterThan')).toBeNull();
    expect(ruleChart(null, 5, 'GreaterThan')).toBeNull();
    expect(BOTTOM - TOP).toBe(146);
  });

  it('suggests a round threshold a little above the 95th percentile, keeping the digits a small value needs', () => {
    expect(suggestThreshold(34)).toBe(45);
    expect(suggestThreshold(7.2)).toBe(9);
    expect(suggestThreshold(1234)).toBe(1500);
    expect(suggestThreshold(0.0042)).toBe(0.0051);
    expect(suggestThreshold(0.5)).toBe(0.6);
    expect(suggestThreshold(0)).toBeNull();
    expect(suggestThreshold(-3)).toBeNull();
    expect(suggestThreshold(null)).toBeNull();
  });
});
