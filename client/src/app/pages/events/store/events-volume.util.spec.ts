import { describe, it, expect } from 'vitest';

import { EventCountsFrameDto } from '../../../core/models/event.model';
import {
  axisPct, fmtBar, fmtBarSpan, fmtFull, fmtSelection, fmtShort, phoneMerge,
  volumeAxis, volumeBucketSeconds, volumeChart, zoomMinutes,
} from './events-volume.util';

/**
 * The arithmetic of the chart above the log list: how wide a bar is, what a frame of counts
 * becomes on the strip, and how its lines read. No DOM here — the strip's spec has that.
 */

const MIN = 60_000, HOUR = 3_600_000, DAY = 86_400_000;
/** 13 Dec 2026, local — a Sunday with no clock change in any zone a test host is likely in. */
const at = (h: number, m = 0, s = 0, day = 13) => new Date(2026, 11, day, h, m, s).getTime();
const NOW = new Date(2026, 11, 13, 14, 30);

const frame = (over: Partial<EventCountsFrameDto> = {}): EventCountsFrameDto => ({
  bucketSeconds: 900,
  buckets: [0, 1, 2, 3].map(i => at(10) + i * 15 * MIN),
  countedFrom: at(10),
  total: 0,
  levels: [],
  ...over,
});

describe('the width of a bar', () => {
  it('is the smallest step that draws the window in 120 bars or fewer', () => {
    expect(volumeBucketSeconds(DAY)).toBe(900);             // 96 bars
    expect(volumeBucketSeconds(2 * HOUR)).toBe(60);         // 120
    expect(volumeBucketSeconds(HOUR)).toBe(30);
    expect(volumeBucketSeconds(15 * MIN)).toBe(10);         // 90 — the tail's chart
    expect(volumeBucketSeconds(3 * DAY)).toBe(3600);        // 72
    expect(volumeBucketSeconds(7 * DAY)).toBe(7200);        // 84
    expect(volumeBucketSeconds(90 * DAY)).toBe(86_400);
    expect(volumeBucketSeconds(365 * DAY)).toBe(604_800);   // 53
    expect(volumeBucketSeconds(30_000)).toBe(1);
  });

  it('goes on in whole weeks past the last step, and never to nothing', () => {
    expect(volumeBucketSeconds(3650 * DAY)).toBe(5 * 604_800);
    expect(volumeBucketSeconds(0)).toBe(1);
    expect(volumeBucketSeconds(-5)).toBe(1);
  });

  it('takes another limit for another strip', () => {
    expect(volumeBucketSeconds(DAY, 48)).toBe(1800);
  });
});

describe('how the strip writes its numbers', () => {
  it('a bar width', () => {
    expect(fmtBar(10)).toBe('10 s');
    expect(fmtBar(60)).toBe('1 min');
    expect(fmtBar(900)).toBe('15 min');
    expect(fmtBar(7200)).toBe('2 h');
    expect(fmtBar(86_400)).toBe('1 day');
    expect(fmtBar(172_800)).toBe('2 days');
  });

  it('a count in full, grouped by a thin space', () => {
    expect(fmtFull(999)).toBe('999');
    expect(fmtFull(12_431)).toBe('12\u202F431');
    expect(fmtFull(2_000_000)).toBe('2\u202F000\u202F000');
  });

  it('a count on a chip', () => {
    expect(fmtShort(undefined)).toBe('0');
    expect(fmtShort(0)).toBe('0');
    expect(fmtShort(999)).toBe('999');
    expect(fmtShort(1000)).toBe('1.0K');
    expect(fmtShort(12_431)).toBe('12.4K');
    expect(fmtShort(999_949)).toBe('999.9K');
    expect(fmtShort(999_950)).toBe('1.0M');     // never "1000.0K"
    expect(fmtShort(2_000_000)).toBe('2.0M');
    expect(fmtShort(1_500_000_000)).toBe('1.5B');
  });

  it('a bar in its tooltip', () => {
    expect(fmtBarSpan(at(11, 30), at(11, 45), NOW)).toBe('13 Dec 11:30 – 11:45');
    expect(fmtBarSpan(at(11, 30), at(11, 30, 10), NOW)).toBe('13 Dec 11:30:00 – 11:30:10');
    expect(fmtBarSpan(at(23, 0), at(1, 0, 0, 14), NOW)).toBe('13 Dec 23:00 – 14 Dec 01:00');
    // A bar that ends at midnight is that day's bar, not one that crosses into the next.
    expect(fmtBarSpan(at(23, 45), at(0, 0, 0, 14), NOW)).toBe('13 Dec 23:45 – 00:00');
    expect(fmtBarSpan(new Date(2025, 11, 13, 11, 30).getTime(), new Date(2025, 11, 13, 11, 45).getTime(), NOW))
      .toBe('13 Dec 2025 11:30 – 11:45');
  });

  it('a selection on its pill', () => {
    expect(fmtSelection(at(11, 15), at(13, 15), NOW)).toBe('11:15 – 13:15');
    expect(fmtSelection(at(11, 15, 10), at(11, 15, 40), NOW)).toBe('11:15:10 – 11:15:40');
    expect(fmtSelection(at(21, 15, 0, 12), at(2, 0), NOW)).toBe('12 Dec 21:15 – 13 Dec 02:00');
  });
});

describe('a frame as bars', () => {
  const counts = frame({
    total: 23,
    // Listed as the server may list them, not in the order of the scale.
    levels: [
      { level: 'Error', count: 3, points: [0, 1, 2, 0] },
      { level: 'Information', count: 18, points: [5, 6, 7, 0] },
      { level: 'Fatal', count: 2, points: [0, 0, 2, 0] },
    ],
  });

  it('stacks every level it holds from the bottom of the scale up', () => {
    const chart = volumeChart(counts, null);
    expect(chart.bars.map(b => b.total)).toEqual([5, 7, 11, 0]);
    expect(chart.bars[2].segments).toEqual([
      { key: 'i', level: 'Information', count: 7 },
      { key: 'e', level: 'Error', count: 2 },
      { key: 'f', level: 'Fatal', count: 2 },
    ]);
    expect(chart.bars[3].segments).toEqual([]);
    expect(chart.max).toBe(11);
    expect(chart.total).toBe(23);
    expect(chart.uncounted).toBe(0);
  });

  it('spans the first bar\u2019s start to the last bar\u2019s end', () => {
    const chart = volumeChart(counts, null);
    expect(chart.fromMs).toBe(at(10));
    expect(chart.toMs).toBe(at(11));
    expect(chart.bucketSeconds).toBe(900);
    expect(chart.bars[1]).toMatchObject({ startMs: at(10, 15), endMs: at(10, 30), counted: true });
  });

  it('draws only the levels the filter picked, in any case', () => {
    const chart = volumeChart(counts, ['error', 'FATAL', 'Warning']);
    expect(chart.bars.map(b => b.total)).toEqual([0, 1, 4, 0]);
    expect(chart.total).toBe(5);
    expect(chart.max).toBe(4);
    expect(volumeChart(counts, []).total).toBe(0);
  });

  it('has a scale to divide by when it is empty', () => {
    expect(volumeChart(frame(), null).max).toBe(1);
  });

  it('holds nothing — not zero — for a bar the count has not reached', () => {
    const chart = volumeChart({ ...counts, countedFrom: at(10, 30) }, null);
    expect(chart.bars.map(b => b.counted)).toEqual([false, false, true, true]);
    expect(chart.bars.map(b => b.total)).toEqual([0, 0, 11, 0]);
    expect(chart.total).toBe(11);
    expect(chart.uncounted).toBe(2);
  });

  it('joins bars from the newest end, and a joined bar is counted only when all of it is', () => {
    const five = frame({
      buckets: [0, 1, 2, 3, 4].map(i => at(10) + i * 15 * MIN),
      countedFrom: at(10, 15),
      levels: [{ level: 'Warning', count: 14, points: [9, 2, 3, 4, 5] }],
    });
    const chart = volumeChart(five, null, 2);
    // The remainder is the OLDEST bar; the newest is a whole pair.
    expect(chart.bars.map(b => [b.startMs, b.endMs])).toEqual([
      [at(10), at(10, 15)], [at(10, 15), at(10, 45)], [at(10, 45), at(11, 15)],
    ]);
    expect(chart.bars.map(b => b.counted)).toEqual([false, true, true]);
    expect(chart.bars.map(b => b.total)).toEqual([0, 5, 9]);
    expect(chart.bucketSeconds).toBe(1800);
    expect(chart.uncounted).toBe(1);
  });

  it('joins enough bars for a phone to hold about 48', () => {
    expect(phoneMerge(96)).toBe(2);
    expect(phoneMerge(120)).toBe(3);
    expect(phoneMerge(48)).toBe(1);
    expect(phoneMerge(10)).toBe(1);
    // A window off the grid has one bucket more than it is bars long: that one joins the rest.
    expect(phoneMerge(97)).toBe(2);                 // a day of quarter hours: 49 bars, not 33
    expect(phoneMerge(49)).toBe(1);
    expect(phoneMerge(98)).toBe(3);
    expect(phoneMerge(1)).toBe(1);
  });
});

describe('the axis under the bars', () => {
  it('writes the window\u2019s ends at the edges and clock marks between, a flag where the day changes', () => {
    const axis = volumeAxis(at(14, 30, 0, 12), at(14, 30), NOW);
    expect(axis.left).toBe('14:30');
    expect(axis.right).toBe('14:30');
    // Every three hours on the clock; 15:00 is too near the left edge to be written.
    expect(axis.ticks.map(t => t.label)).toEqual(['18:00', '21:00', '13 Dec', '03:00', '06:00', '09:00', '12:00']);
    expect(axis.ticks.map(t => t.day)).toEqual([false, false, true, false, false, false, false]);
    expect(axis.ticks[0].pct).toBeCloseTo((3.5 / 24) * 100, 6);
  });

  it('counts in days when the window is days long', () => {
    const axis = volumeAxis(at(14, 30, 0, 6), at(14, 30), NOW);
    expect(axis.ticks.every(t => t.day)).toBe(true);
    // 7 Dec 00:00 is under six per cent in: the left edge's own label is there.
    expect(axis.ticks.map(t => t.label)).toEqual(['8 Dec', '9 Dec', '10 Dec', '11 Dec', '12 Dec', '13 Dec']);
    expect(axis.left).toBe('14:30');
    // The last flag is written towards the right edge, which gives its place up to it.
    expect(axis.right).toBe('');
  });

  it('writes seconds when the marks are closer than a minute', () => {
    const axis = volumeAxis(at(14, 29), at(14, 30), NOW);
    expect(axis.left).toBe('14:29:00');
    expect(axis.right).toBe('14:30:00');
    expect(axis.ticks.map(t => t.label)).toEqual(['14:29:10', '14:29:20', '14:29:30', '14:29:40', '14:29:50']);
  });

  it('keeps every mark clear of the edges, and has none for no window', () => {
    for (const t of volumeAxis(at(14, 15), at(14, 30), NOW).ticks) {
      expect(t.pct).toBeGreaterThanOrEqual(6);
      expect(t.pct).toBeLessThanOrEqual(94);
    }
    expect(volumeAxis(at(14), at(14), NOW)).toEqual({ left: '', right: '', ticks: [] });
  });

  it('places an instant on it, and nothing off it', () => {
    expect(axisPct(at(10, 30), at(10), at(11))).toBe(50);
    expect(axisPct(at(9), at(10), at(11))).toBe(0);
    expect(axisPct(at(12), at(10), at(11))).toBe(100);
    expect(axisPct(at(10), at(10), at(10))).toBe(0);
  });
});

describe('a zoom in whole minutes', () => {
  const minutes = (from: number, to: number) => {
    const z = zoomMinutes(from, to);
    return [z.from.getTime(), z.to.getTime()];
  };

  it('starts at the selection\u2019s minute and ends with the last minute it touches', () => {
    // 11:15 up to, not including, 13:15: the last minute in it is 13:14.
    expect(minutes(at(11, 15), at(13, 15))).toEqual([at(11, 15), at(13, 14)]);
    expect(minutes(at(11, 15, 30), at(11, 17))).toEqual([at(11, 15), at(11, 16)]);
    expect(minutes(at(11, 15, 30), at(11, 17, 1))).toEqual([at(11, 15), at(11, 17)]);
  });

  it('is one minute for a selection inside one', () => {
    expect(minutes(at(11, 15, 10), at(11, 15, 40))).toEqual([at(11, 15), at(11, 15)]);
    expect(minutes(at(11, 15), at(11, 15))).toEqual([at(11, 15), at(11, 15)]);
  });
});
