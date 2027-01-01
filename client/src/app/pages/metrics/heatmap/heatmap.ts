import {
  Component, input, output, computed, effect, viewChild, ElementRef,
  ChangeDetectionStrategy, OnDestroy,
} from '@angular/core';
import type { Chart as ChartJs } from 'chart.js';
import { loadChart, rootPx, rootToken } from '../../../shared/utils/chart-lazy';
import { format } from 'date-fns';
import { HeatmapDto } from '../../../core/models/metric.model';

interface Cell { x: number; y: number; v: number; }

@Component({
  selector: 'app-heatmap',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (!hasData()) {
      <div class="hm-empty">No histogram data</div>
    }
    <div class="hm-wrap" [style.display]="hasData() ? 'block' : 'none'">
      <canvas #cv></canvas>
    </div>
  `,
  styles: [`
    :host { display: block; width: 100%; }
    .hm-wrap { position: relative; height: 240px; }
    .hm-empty {
      height: 240px; display: flex; align-items: center; justify-content: center;
      color: var(--text-muted); font-size: var(--fs-md);
    }
  `],
})
export class HeatmapComponent implements OnDestroy {
  readonly data  = input<HeatmapDto | null>(null);
  /** Multiply bucket bounds for display (e.g. 1000 for seconds → ms). */
  readonly scale = input<number>(1);
  /** Whether a cell opens anything; where it does not, the pointer over it does not say so, and a click is nothing. */
  readonly clickable = input(true);
  /** Emitted when a cell is clicked — for trace correlation (values already scaled). */
  readonly cellClick = output<{ tsMs: number; loMs: number; hiMs: number; count: number }>();

  private cv = viewChild<ElementRef<HTMLCanvasElement>>('cv');
  private chart?: ChartJs;
  /** Monotonic guard: only the newest async render may create a chart. */
  private renderSeq = 0;

  hasData = computed(() => {
    const d = this.data();
    return !!d && d.columns.length > 0 && d.bounds.length > 0;
  });

  constructor() {
    effect(() => {
      const d = this.data();
      const scale = this.scale();
      const canvas = this.cv()?.nativeElement;
      if (!canvas || !d || !this.hasData()) { this.destroy(); return; }
      void this.render(canvas, d, scale);
    });
  }

  ngOnDestroy() { this.destroy(); }
  private destroy() { this.chart?.destroy(); this.chart = undefined; }

  private async render(canvas: HTMLCanvasElement, d: HeatmapDto, scale: number) {
    const seq = ++this.renderSeq;
    this.destroy();

    const nBuckets = d.bounds.length + 1;
    const cols = d.columns;

    let max = 0;
    const cells: Cell[] = [];
    for (const c of cols) {
      for (let bi = 0; bi < nBuckets; bi++) {
        const v = c.counts[bi] ?? 0;
        if (v > max) max = v;
        if (v > 0) cells.push({ x: c.ts, y: bi, v });
      }
    }
    if (max <= 0) return;

    const xMin = cols[0].ts;
    const xMax = cols[cols.length - 1].ts;

    const ChartCtor = await loadChart();
    // The axes are canvas text: their size and colour come from the same tokens as the page.
    const tick = rootToken('--text-muted', '#AFB6B8');
    const tipBg = rootToken('--bg-secondary', '#2A2F30'), tipLine = rootToken('--border', '#454C4D');
    const tipTitle = rootToken('--text-primary', '#F1F4F5'), tipBody = rootToken('--text-secondary', '#D0D5D7');
    if (seq !== this.renderSeq) return; // superseded by a newer render while loading
    this.chart = new ChartCtor(canvas, {
      type: 'matrix',
      data: {
        datasets: [{
          label: 'distribution',
          data: cells as any,
          backgroundColor: (ctx: any) => colorRamp((ctx.raw?.v ?? 0) / max),
          borderWidth: 0,
          width:  ({ chart }: any) => Math.max(1, (chart.chartArea?.width  ?? 0) / Math.max(1, cols.length)),
          height: ({ chart }: any) => Math.max(1, (chart.chartArea?.height ?? 0) / nBuckets),
        } as any],
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        animation: false,
        onHover: (e: any, els: any[]) => {
          const t = e?.native?.target; if (t) t.style.cursor = els.length && this.clickable() ? 'pointer' : 'default';
        },
        onClick: (_e: any, els: any[]) => {
          if (!els.length || !this.clickable()) return;
          const raw = (this.chart!.data.datasets[0].data as any[])[els[0].index];
          if (!raw) return;
          const bi = raw.y as number;
          // A null bound (#92, see boundLabel): no lower limit / no upper limit on the trace search.
          const lo = bi === 0 ? 0 : (d.bounds[bi - 1] ?? 0) * scale;
          const hi = bi < d.bounds.length ? (d.bounds[bi] ?? Number.POSITIVE_INFINITY) * scale : Number.POSITIVE_INFINITY;
          this.cellClick.emit({ tsMs: raw.x as number, loMs: lo, hiMs: hi, count: raw.v as number });
        },
        scales: {
          x: {
            type: 'linear',
            min: xMin, max: xMax,
            offset: false,
            ticks: { color: tick, maxTicksLimit: 6, font: { size: rootPx('--fs-2xs', 10) },
                     callback: (v: any) => format(new Date(Number(v)), 'HH:mm') },
            grid: { display: false }, border: { display: false },
          },
          y: {
            type: 'linear',
            min: -0.5, max: nBuckets - 0.5,
            offset: false,
            ticks: { color: tick, font: { size: rootPx('--fs-3xs', 9) }, stepSize: 1,
                     callback: (v: any) => boundLabel(d.bounds, Math.round(Number(v)), scale) },
            grid: { display: false }, border: { display: false },
          },
        },
        plugins: {
          legend: { display: false },
          tooltip: {
            backgroundColor: tipBg, borderColor: tipLine, borderWidth: 1,
            titleColor: tipTitle, bodyColor: tipBody, padding: 8,
            callbacks: {
              title: (items: any) => format(new Date(Number(items[0].raw.x)), 'HH:mm:ss'),
              label: (item: any) => `${bucketRange(d.bounds, item.raw.y, scale)}: ${item.raw.v}`,
            },
          },
        },
      },
    });

    // When swapped into view, the container may have had zero width during the Angular
    // transition; force a resize once layout settles so Chart.js re-measures (avoids a 0×0 canvas).
    requestAnimationFrame(() => this.chart?.resize());
  }
}

/**
 * The y-axis label of bucket `bi`: its lower bound, scaled. The server answers a bound it cannot
 * represent (NaN, an exporter's explicit ±Infinity) as `null` (#92); `?? 0` labelled it "0", a real
 * bound it is not — it is marked "—".
 */
export function boundLabel(bounds: readonly (number | null)[], bi: number, scale: number): string {
  if (bi <= 0) return '0';
  if (bi > bounds.length) return '∞';
  const lower = bounds[bi - 1];
  return lower == null ? '—' : fmtNum(lower * scale);
}

/** The tooltip range of bucket `bi`, scaled; "—" when either end is a null bound (see boundLabel). */
export function bucketRange(bounds: readonly (number | null)[], bi: number, scale: number): string {
  const lower = bi === 0 ? 0 : bounds[bi - 1];
  const upper = bi < bounds.length ? bounds[bi] : Infinity;
  if (lower == null || upper == null) return '—';
  const lo = lower * scale;
  const hi = upper === Infinity ? Infinity : upper * scale;
  return hi === Infinity ? `> ${fmtNum(lo)}` : `${fmtNum(lo)}–${fmtNum(hi)}`;
}

function fmtNum(v: number): string {
  if (!isFinite(v)) return '∞';
  if (v >= 1000) return (v / 1000).toFixed(1) + 'k';
  if (v >= 1)    return v.toFixed(0);
  return v.toFixed(2);
}

/** 0..1 → one hue, aqua, from near the ground to near white: more is lighter, and no step of it is
 *  the amber or the red that mean trouble elsewhere. sqrt lifts low counts. */
function colorRamp(t: number): string {
  t = Math.max(0, Math.min(1, Math.sqrt(t)));
  const stops = [
    [49, 68, 66], [49, 111, 105], [63, 158, 148], [88, 209, 197], [190, 249, 241],
  ];
  const seg = t * (stops.length - 1);
  const i = Math.min(stops.length - 2, Math.floor(seg));
  const f = seg - i;
  const a = stops[i], b = stops[i + 1];
  return `rgb(${Math.round(a[0] + (b[0] - a[0]) * f)},${Math.round(a[1] + (b[1] - a[1]) * f)},${Math.round(a[2] + (b[2] - a[2]) * f)})`;
}
