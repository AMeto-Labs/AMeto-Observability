import { format } from 'date-fns';

import { EventCountsFrameDto, LEVELS } from '../../../core/models/event.model';
import { fmtPoint } from '../../../shared/utils/time-range';

/**
 * The chart above the log list (design canvas, page `logs-next`, boards "LogsNext-chart" and
 * "LogsNext-chart-states"): what a bar is, how wide, and how the strip's lines read. Pure, so the
 * store and the strip agree by construction and the arithmetic is tested without a DOM.
 */

/** A bar is one of these many seconds wide — the first that keeps the window within {@link VOLUME_MAX_BARS}. */
export const VOLUME_STEPS: readonly number[] = [
  1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10_800, 21_600, 43_200, 86_400, 172_800, 604_800,
];

/** The most bars the strip draws: 96 for a day of 15-minute bars, 120 for two hours of minutes. */
export const VOLUME_MAX_BARS = 120;

/** The phone's strip is a third as wide, so its bars are merged down to about this many. */
export const VOLUME_PHONE_BARS = 48;

/** The live chart: the last fifteen minutes in ten-second bars, asked again this often. */
export const VOLUME_LIVE_WINDOW_MS = 15 * 60_000;
export const VOLUME_LIVE_BUCKET_S = 10;
export const VOLUME_LIVE_EVERY_MS = 10_000;

/**
 * The bar width for a window: the smallest step that draws it in {@link VOLUME_MAX_BARS} bars or
 * fewer. The server aligns bars to the epoch, so a window that does not start on a step has one
 * bar more than its length holds; that one is allowed for.
 */
export function volumeBucketSeconds(spanMs: number, maxBars = VOLUME_MAX_BARS): number {
  const seconds = Math.max(1, spanMs / 1000);
  for (const step of VOLUME_STEPS) if (Math.ceil(seconds / step) <= maxBars) return step;
  return Math.ceil(seconds / maxBars / 604_800) * 604_800;
}

/** `10 s`, `1 min`, `15 min`, `2 h`, `1 day`. */
export function fmtBar(seconds: number): string {
  if (seconds < 60) return `${seconds} s`;
  if (seconds % 86_400 === 0) { const d = seconds / 86_400; return d === 1 ? '1 day' : `${d} days`; }
  if (seconds % 3600 === 0) return `${seconds / 3600} h`;
  return `${Math.round(seconds / 60)} min`;
}

/** `12 431` — a count in full, grouped by a thin space, as the strip's caption writes it. */
export function fmtFull(n: number): string {
  return Math.round(n).toString().replace(/\B(?=(\d{3})+(?!\d))/g, '\u202F');
}

/** `0`, `999`, `12.4K`, `2.0M` — a count short enough for a chip or the scale's top. */
export function fmtShort(n: number | undefined): string {
  if (!n) return '0';
  if (n < 1000) return String(n);
  if (n < 999_950) return `${(n / 1000).toFixed(1)}K`;
  if (n < 999_950_000) return `${(n / 1_000_000).toFixed(1)}M`;
  return `${(n / 1_000_000_000).toFixed(1)}B`;
}

/** `ERR`, `WRN` … for a level key of {@link VolumeSegment}. */
export const LEVEL_KEY_SHORT: Readonly<Record<string, string>> = {
  v: 'VRB', d: 'DBG', i: 'INF', w: 'WRN', e: 'ERR', f: 'FTL',
};

/** One level's share of a bar. */
export interface VolumeSegment {
  /** The level's first letter, lower case: `i`, `w`, `e` … — the suffix of its colour class. */
  key: string;
  level: string;
  count: number;
}

export interface VolumeBar {
  startMs: number;
  endMs: number;
  /** The events of the levels drawn. */
  total: number;
  /** Bottom to top: Verbose … Fatal, the levels that have an event in this bar only. */
  segments: VolumeSegment[];
  /** False for a bar the count has not reached: it holds nothing yet, not zero. */
  counted: boolean;
}

export interface VolumeChart {
  bars: VolumeBar[];
  /** The tallest bar, for the scale; at least 1 so a height is never a division by zero. */
  max: number;
  /** The events of the levels drawn, over the counted bars. */
  total: number;
  /** The axis: the first bar's start and the last bar's end. */
  fromMs: number;
  toMs: number;
  bucketSeconds: number;
  /** How many bars at the old end are not counted. */
  uncounted: number;
}

const LEVEL_KEY: Readonly<Record<string, string>> = {
  verbose: 'v', debug: 'd', information: 'i', warning: 'w', error: 'e', fatal: 'f',
};

/**
 * The frame as bars. `levels` are the levels to draw — the applied filter's — or null for every
 * level the frame holds. `merge` joins that many adjacent bars into one (the phone's strip); the
 * joined bar is counted only when all of its parts are.
 */
export function volumeChart(frame: EventCountsFrameDto, levels: readonly string[] | null, merge = 1): VolumeChart {
  const stepMs = frame.bucketSeconds * 1000;
  const want = levels ? new Set(levels.map(l => l.toLowerCase())) : null;
  // Stacked in the order of the scale, whatever order the server listed the series in.
  const series = (LEVELS as readonly string[])
    .map(name => frame.levels.find(s => s.level.toLowerCase() === name.toLowerCase()))
    .filter((s): s is NonNullable<typeof s> => !!s && (!want || want.has(s.level.toLowerCase())));

  const n = frame.buckets.length;
  const by = Math.max(1, Math.floor(merge));
  const bars: VolumeBar[] = [];
  let max = 0, total = 0, uncounted = 0;
  // Joined from the NEW end, so the newest bar is always a whole one and a remainder, if any,
  // is the oldest bar — the one a window's ragged start already makes narrower.
  for (let hi = n; hi > 0; hi -= by) {
    const lo = Math.max(0, hi - by);
    const counted = frame.buckets[lo] >= frame.countedFrom;
    const segments: VolumeSegment[] = [];
    let sum = 0;
    if (counted) {
      for (const s of series) {
        let c = 0;
        for (let b = lo; b < hi; b++) c += s.points[b] ?? 0;
        if (c > 0) {
          segments.push({ key: LEVEL_KEY[s.level.toLowerCase()] ?? 'i', level: s.level, count: c });
          sum += c;
        }
      }
    } else {
      uncounted++;
    }
    bars.push({ startMs: frame.buckets[lo], endMs: frame.buckets[hi - 1] + stepMs, total: sum, segments, counted });
    if (sum > max) max = sum;
    total += sum;
  }
  bars.reverse();
  return {
    bars, max: Math.max(1, max), total,
    fromMs: n ? frame.buckets[0] : 0,
    toMs: n ? frame.buckets[n - 1] + stepMs : 0,
    bucketSeconds: frame.bucketSeconds * by,
    uncounted,
  };
}

/**
 * How many adjacent bars the phone's strip joins so that about {@link VOLUME_PHONE_BARS} are
 * left. A window that starts off the grid has one bucket more than its length in bars — a day
 * of quarter hours is 97 — and that one does not halve the count again: 49 bars, not 33.
 */
export function phoneMerge(bars: number): number {
  return Math.max(1, Math.ceil((bars - 1) / VOLUME_PHONE_BARS));
}

/**
 * A bar's span as its tooltip writes it: `13 Dec 11:30 – 11:45`, with seconds when the bars are
 * narrower than a minute and the second date when the bar crosses midnight.
 */
export function fmtBarSpan(startMs: number, endMs: number, now = new Date()): string {
  const from = new Date(startMs), to = new Date(endMs);
  const seconds = (endMs - startMs) < 60_000 || from.getSeconds() !== 0 || to.getSeconds() !== 0;
  const time = seconds ? 'HH:mm:ss' : 'HH:mm';
  const day = (d: Date) => format(d, d.getFullYear() === now.getFullYear() ? 'd MMM' : 'd MMM yyyy');
  const sameDay = from.toDateString() === to.toDateString()
    // A bar that ends exactly at midnight is still that day's bar.
    || (to.getHours() === 0 && to.getMinutes() === 0 && to.getSeconds() === 0 && endMs - startMs <= 86_400_000
        && new Date(endMs - 1).toDateString() === from.toDateString());
  return sameDay
    ? `${day(from)} ${format(from, time)} – ${format(to, time)}`
    : `${day(from)} ${format(from, time)} – ${day(to)} ${format(to, time)}`;
}

/** A selection's span on its pill: `11:15 – 13:15`, with the dates when it crosses a day. */
export function fmtSelection(startMs: number, endMs: number, now = new Date()): string {
  const from = new Date(startMs), to = new Date(endMs);
  if (from.toDateString() === to.toDateString()) {
    const seconds = from.getSeconds() !== 0 || to.getSeconds() !== 0;
    const time = seconds ? 'HH:mm:ss' : 'HH:mm';
    return `${format(from, time)} – ${format(to, time)}`;
  }
  return `${fmtPoint(from, now)} – ${fmtPoint(to, now)}`;
}

export interface VolumeTick {
  pct: number;
  label: string;
  /** A date change: drawn as a small flag (`13 Dec`) rather than a time. */
  day: boolean;
}

export interface VolumeAxis {
  /** The window's two ends, written at the axis's two edges. */
  left: string;
  right: string;
  /** The marks between them. */
  ticks: VolumeTick[];
}

const DAY_MS = 86_400_000;
const TICK_STEPS_MS: readonly number[] = [
  10_000, 30_000, 60_000, 2 * 60_000, 5 * 60_000, 10 * 60_000, 15 * 60_000, 30 * 60_000,
  3_600_000, 2 * 3_600_000, 3 * 3_600_000, 6 * 3_600_000, 12 * 3_600_000,
  DAY_MS, 2 * DAY_MS, 7 * DAY_MS, 14 * DAY_MS, 30 * DAY_MS,
];

/** How near an edge a mark may come before its label would run into the edge's own. */
const EDGE_CLEAR_PCT = 6;
/** A date flag is written rightwards from its mark: past this it would reach the right edge's label. */
const FLAG_CLEAR_PCT = 88;

/**
 * The line under the bars, on the LOCAL clock: the window's ends at the two edges, as times, and
 * about eight marks between them — `HH:mm` (with seconds under a minute), a date where the day
 * changes and for steps of a day or more. No mark within {@link EDGE_CLEAR_PCT} of an edge; and
 * where a date flag stands near the right edge, the edge gives its place up to it.
 *
 * <p>Marks are placed from the local midnight before the start, one step at a time on the
 * timeline; a day's marks therefore sit on the hour except across a DST change, where they keep
 * their spacing and read an hour off for the rest of that day — the price of the short steps
 * Statistics' own axis has no need of.</p>
 */
export function volumeAxis(fromMs: number, toMs: number, now = new Date(), maxTicks = 8): VolumeAxis {
  const span = toMs - fromMs;
  if (span <= 0) return { left: '', right: '', ticks: [] };
  const step = TICK_STEPS_MS.find(s => span / s <= maxTicks) ?? Math.ceil(span / maxTicks / DAY_MS) * DAY_MS;
  const day = (d: Date) => format(d, d.getFullYear() === now.getFullYear() ? 'd MMM' : 'd MMM yyyy');
  const time = step < 60_000 ? 'HH:mm:ss' : 'HH:mm';

  const start = new Date(fromMs);
  const midnight = new Date(start.getFullYear(), start.getMonth(), start.getDate()).getTime();
  const ticks: VolumeTick[] = [];
  for (let t = midnight + Math.ceil((fromMs - midnight) / step) * step; t < toMs; t += step) {
    const pct = ((t - fromMs) / span) * 100;
    if (pct < EDGE_CLEAR_PCT || pct > 100 - EDGE_CLEAR_PCT) continue;
    const d = new Date(t);
    const isMidnight = d.getHours() === 0 && d.getMinutes() === 0 && d.getSeconds() === 0;
    if (step >= DAY_MS || isMidnight) ticks.push({ pct, label: day(d), day: true });
    else ticks.push({ pct, label: format(d, time), day: false });
  }
  const last = ticks[ticks.length - 1];
  return {
    left: format(new Date(fromMs), time),
    right: last?.day && last.pct > FLAG_CLEAR_PCT ? '' : format(new Date(toMs), time),
    ticks,
  };
}

/** A position on the axis as a percentage, clamped to it. */
export function axisPct(ms: number, fromMs: number, toMs: number): number {
  if (toMs <= fromMs) return 0;
  return Math.min(100, Math.max(0, ((ms - fromMs) / (toMs - fromMs)) * 100));
}

/**
 * A zoom's bounds as the range inputs hold them — whole minutes: the start goes down to its
 * minute and the end up to the last minute the selection touches (the To bound is a minute and
 * the whole of it is in the window). A selection inside one minute is that minute.
 */
export function zoomMinutes(startMs: number, endMs: number): { from: Date; to: Date } {
  const from = Math.floor(startMs / 60_000) * 60_000;
  const lastTouched = Math.floor((Math.max(endMs, startMs + 1) - 1) / 60_000) * 60_000;
  return { from: new Date(from), to: new Date(Math.max(lastTouched, from)) };
}
