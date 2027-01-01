import { AlertComparator, AlertPreviewHistory } from '../../../core/models/alert.model';
import { seriesColor } from '../../../shared/utils/series-palette';

export interface RuleChart {
  w: number; h: number;
  ml: number; mr: number; mt: number; ph: number;
  label: string;
  series: { label: string; color: string; d: string }[];
  thresholdY: number;
  yTicks: { y: number; label: string }[];
  xTicks: { x: number; label: string; anchor: 'start' | 'middle' | 'end' }[];
  /** Points past the threshold — where the rule's value crossed it, not when a notification would have gone. */
  bands: { x: number; w: number }[];
}

const W = 496, H = 170, ML = 40, MR = 8, MT = 6, MB = 18;

/** Whether a value is past the threshold — the comparison the verdict makes, strict or not as the rule says. */
export function pastThreshold(v: number, comparator: AlertComparator, threshold: number): boolean {
  switch (comparator) {
    case 'GreaterThan':    return v >  threshold;
    case 'GreaterOrEqual': return v >= threshold;
    case 'LessThan':       return v <  threshold;
    default:               return v <= threshold;
  }
}

/**
 * The history check as a chart: the value of each group the server drew (or the rule's own value
 * when it has none) against the threshold, the points past it shaded. The axis spans what there is
 * to show — the values and the threshold, 0 included — so a measure under 1, or below 0, is drawn
 * at its own scale rather than pressed flat against an axis that starts at 0 and ends at 1.
 * <code>whatIsRead</code> is what the legend calls the line of a rule without groups.
 */
export function ruleChart(
  history: AlertPreviewHistory | null, threshold: number, comparator: AlertComparator, whatIsRead = 'value',
): RuleChart | null {
  const points = history?.points ?? [];
  if (!history || points.length === 0) return null;

  const pw = W - ML - MR, ph = H - MT - MB;
  const n = points.length;
  const grouped = history.groups.length > 0;

  let lo = Math.min(0, threshold), hi = Math.max(0, threshold);
  for (const p of points) {
    for (const v of [p.value, ...p.groups]) {
      if (v == null || !Number.isFinite(v)) continue;
      if (v < lo) lo = v;
      if (v > hi) hi = v;
    }
  }
  const [ymin, ymax] = niceRange(lo, hi);
  const x = (i: number) => n === 1 ? ML + pw : ML + pw * i / (n - 1);
  const y = (v: number) => MT + ph * (1 - (Math.min(Math.max(v, ymin), ymax) - ymin) / (ymax - ymin));

  const path = (pick: (i: number) => number | null) => {
    let d = '', pen = false;
    for (let i = 0; i < n; i++) {
      const v = pick(i);
      if (v == null) { pen = false; continue; }
      d += `${pen ? 'L' : 'M'}${x(i).toFixed(1)},${y(v).toFixed(1)}`;
      pen = true;
    }
    // A lone point draws nothing as a path: a short tick makes it visible.
    if (n === 1 && d) d += `L${(x(0) - 6).toFixed(1)},${d.split(',')[1]}`;
    return d;
  };

  const series = grouped
    ? history.groups.map((g, k) => ({ label: g.label, color: seriesColor(k), d: path(i => points[i].groups[k] ?? null) }))
    : [{ label: whatIsRead, color: seriesColor(0), d: path(i => points[i].value) }];

  const half = n > 1 ? pw / (n - 1) / 2 : 4;
  const bands: RuleChart['bands'] = [];
  for (let i = 0; i < n; i++) {
    const v = points[i].value;
    if (v == null || !pastThreshold(v, comparator, threshold)) continue;
    const x0 = Math.max(ML, x(i) - half), x1 = Math.min(W - MR, x(i) + half);
    bands.push({ x: +x0.toFixed(1), w: +(x1 - x0).toFixed(1) });
  }

  const time = (iso: string) => {
    const d = new Date(iso);
    const hm = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
    return history.range === '7d' ? `${String(d.getDate()).padStart(2, '0')}/${String(d.getMonth() + 1).padStart(2, '0')}` : hm;
  };
  const mid = Math.floor((n - 1) / 2);
  const xTicks: RuleChart['xTicks'] = n === 1
    ? [{ x: x(0), label: 'now', anchor: 'end' }]
    : [
        { x: x(0), label: time(points[0].at), anchor: 'start' },
        // Two points have no middle of their own: it would be the first, labelled twice.
        ...(mid > 0 ? [{ x: x(mid), label: time(points[mid].at), anchor: 'middle' as const }] : []),
        { x: x(n - 1), label: 'now', anchor: 'end' },
      ];

  const ticks = ymin < 0 && ymax > 0 ? [ymin, 0, ymax] : [ymin, (ymin + ymax) / 2, ymax];
  return {
    w: W, h: H, ml: ML, mr: MR, mt: MT, ph,
    label: `The rule's value over the last ${history.range}, against the threshold ${threshold}`,
    series,
    thresholdY: +y(threshold).toFixed(1),
    yTicks: ticks.map(v => ({ y: +y(v).toFixed(1), label: fmtTick(v) })),
    xTicks,
    bands,
  };
}

/**
 * A threshold a little past the 95th percentile of the value over the range — rarely crossed by
 * what the range held — rounded up to a number a person would write, keeping the digits a value
 * under 1 needs (0.0042 suggests 0.0051, not 1). A value at or below 0 suggests nothing.
 */
export function suggestThreshold(p95: number | null): number | null {
  if (p95 == null || !(p95 > 0)) return null;
  return roundUp(p95 * 1.2);
}

function roundUp(v: number): number {
  if (v < 1) {
    // Two significant digits, rounded up — the step itself computed in whole numbers, so 0.0051 is not 0.005100000000000001.
    const decimals = 1 - Math.floor(Math.log10(v));
    const scale = Math.pow(10, decimals);
    return Math.ceil(v * scale - 1e-9) / scale;
  }
  if (v < 10) return Math.ceil(v);
  if (v < 100) return Math.ceil(v / 5) * 5;
  if (v < 1000) return Math.ceil(v / 10) * 10;
  const mag = Math.pow(10, Math.floor(Math.log10(v)) - 1);
  return Math.ceil(v / mag) * mag;
}

/** The axis: [lo, hi] widened by a tenth and out to round bounds — never empty. */
function niceRange(lo: number, hi: number): [number, number] {
  if (hi === lo) hi = lo + (lo === 0 ? 1 : Math.abs(lo));
  const pad = (hi - lo) * 0.1;
  const top = hi > 0 ? niceBound(hi + pad) : 0;
  const bottom = lo < 0 ? -niceBound(-(lo - pad)) : 0;
  return [bottom, top];
}

/** The smallest of 1, 2, 2.5, 5 and 10 times a power of ten at or above a positive v. */
function niceBound(v: number): number {
  const mag = Math.pow(10, Math.floor(Math.log10(v)));
  for (const m of [1, 2, 2.5, 5, 10]) if (v <= m * mag * (1 + 1e-9)) return +(m * mag).toPrecision(12);
  return 10 * mag;
}

function fmtTick(v: number): string {
  const a = Math.abs(v);
  if (a >= 1_000_000) return `${+(v / 1_000_000).toFixed(1)}M`;
  if (a >= 1000) return `${+(v / 1000).toFixed(1)}k`;
  if (a >= 1 || v === 0) return `${+v.toFixed(1)}`;
  return `${+v.toPrecision(2)}`;
}
