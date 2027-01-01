import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Chart } from 'chart.js';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

import { ViewPermission } from '../../core/models/auth.model';
import { HeatmapDto, MetricCatalogDto } from '../../core/models/metric.model';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { loadChart } from '../../shared/utils/chart-lazy';
import { MetricsComponent } from './metrics';

/**
 * A cell of the heatmap opens the traces around it, and an exemplar its own trace: for those who may read traces.
 * Whoever may not has the same charts, with nothing to click and no hand over them.
 */
describe('Metrics — the ways to traces', () => {
  const histogram: MetricCatalogDto = {
    name: 'http.server.request.duration', type: 'Histogram', unit: 'ms', labelKeys: [], cardinality: 1, lastSeenMs: Date.now(),
  };
  const heatmap = { bounds: [5, 10], columns: [{ ts: 1_000, counts: [1, 2, 3] }, { ts: 2_000, counts: [3, 2, 1] }] } as unknown as HeatmapDto;
  const searchTraces = vi.fn(() => of([]));
  let fixture: ComponentFixture<MetricsComponent>;
  const has = signal(0);

  /** The chart on the page, once it is drawn. */
  async function chart(view: 'lines' | 'heatmap', scopes: number): Promise<Chart> {
    has.set(scopes);
    TestBed.configureTestingModule({
      imports: [MetricsComponent],
      providers: [
        provideRouter([]),
        { provide: AuthService, useValue: { isAdmin: signal(false), can: (p: number) => (has() & p) === p } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: ApiService, useValue: {
          getMetricCatalog:   () => of([histogram]),
          getMetricHeatmap:   () => of(heatmap),
          getMetricExemplars: () => of([{ ts: 1_000_000_000, value: 7, traceId: 'ab'.repeat(16) }]),
          queryMetricAgg:     () => of([]),
          getSearchHistory:   () => of([]),
          searchTraces,
        } },
      ],
    });
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    fixture = TestBed.createComponent(MetricsComponent);
    fixture.componentInstance.viewMode.set(view);
    await fixture.whenStable();
    return vi.waitFor(() => {
      const drawn = Chart.getChart(fixture.nativeElement.querySelector('canvas'));
      if (!drawn) throw new Error('no chart yet');
      return drawn;
    });
  }

  /** The cursor over the first point of the chart's last dataset, after which the point is clicked. */
  function press(drawn: Chart): string {
    const point = [{ datasetIndex: drawn.data.datasets.length - 1, index: 0 }] as never;
    const target = document.createElement('canvas');
    drawn.options.onHover?.({ native: { target } } as never, point, drawn);
    drawn.options.onClick?.({} as never, point, drawn);
    return target.style.cursor;
  }

  // The library is loaded with the first chart, which is not to be waited for inside a test.
  beforeAll(async () => { await loadChart(); });
  beforeEach(() => {
    searchTraces.mockClear();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    // A canvas jsdom can draw on: every call of its context is taken and does nothing.
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(function (this: HTMLCanvasElement) {
      const own: Record<string | symbol, unknown> = { canvas: this, measureText: () => ({ width: 0 }) };
      return new Proxy(own, { get: (o, k) => k in o ? o[k] : () => undefined, set: (o, k, v) => { o[k] = v; return true; } }) as never;
    });
  });
  afterEach(() => {
    fixture.destroy();
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  const METRICS = ViewPermission.Metrics;

  it('are a cell of the heatmap', async () => {
    expect(press(await chart('heatmap', METRICS | ViewPermission.Traces))).toBe('pointer');
    expect([searchTraces.mock.calls.length, fixture.componentInstance.corrOpen()]).toEqual([1, true]);
    const list = async () => { fixture.changeDetectorRef.markForCheck(); await fixture.whenStable(); return fixture.nativeElement.querySelectorAll('.corr-drawer').length; };
    expect(await list()).toBe(1);
    has.set(METRICS);   // taken away with the list open
    expect(await list()).toBe(0);
  });

  it('are not a cell for whoever may not read traces', async () => {
    expect(press(await chart('heatmap', METRICS))).not.toBe('pointer');
    expect([searchTraces.mock.calls.length, fixture.componentInstance.corrOpen()]).toEqual([0, false]);
  });

  it('are an exemplar', async () => {
    expect(press(await chart('lines', METRICS | ViewPermission.Traces))).toBe('pointer');
    expect(TestBed.inject(Router).navigate).toHaveBeenCalledWith(['/traces'], { queryParams: { trace: 'ab'.repeat(16) } });
  });

  it('are not an exemplar for whoever may not read traces: its dot stands', async () => {
    const drawn = await chart('lines', METRICS);
    expect([drawn.data.datasets.at(-1)!.label, press(drawn)]).toEqual(['exemplars', '']);
    // The page itself writes its query into its own address.
    expect(TestBed.inject(Router).navigate).not.toHaveBeenCalledWith(['/traces'], expect.anything());
  });
});
