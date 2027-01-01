import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';
import { MetricsComponent } from './metrics';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { MetricCatalogDto } from '../../core/models/metric.model';
import { SpanQueryParams } from '../../core/models/span.model';

/**
 * A HEATMAP CELL ASKS FOR THE TRACES AROUND IT WITH BOUNDS THE LIST APPLIES (D7).
 *
 * <p>The panel searches whole milliseconds around the cell, its minimum held at 1. The trace list
 * used to drop a maximum of 0; it now applies it, and refuses a minimum above the maximum. The first
 * cell of OTel's default bounds is (−∞, 0], and asked [1, 0]: refused, and the panel turns a refusal
 * into no traces at all. The minimum is held at 0 now, and so is the maximum, so a cell asks
 * [floor(low), ceil(high)] — never a minimum above the maximum.</p>
 */
describe('the Metrics heatmap\'s trace panel', () => {
  const histogram: MetricCatalogDto = {
    name: 'http.server.request.duration', type: 'Histogram', unit: 's',
    labelKeys: ['http.route'], cardinality: 1, lastSeenMs: Date.now(),
  };

  function boot() {
    const searchTraces = vi.fn((_: SpanQueryParams) => of([]));
    const api = {
      getMetricCatalog:   () => of([histogram]),
      getMetricHeatmap:   () => of(null),
      getMetricExemplars: () => of([]),
      queryMetricAgg:     () => of([]),
      queryMetricExpr:    () => of(null),
      getSearchHistory:   () => of([]),
      recordSearch:       () => of(null),
      searchTraces,
    };
    TestBed.configureTestingModule({
      imports: [MetricsComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(false), can: () => true } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      ],
    });
    const fixture = TestBed.createComponent(MetricsComponent);
    fixture.componentInstance.viewMode.set('heatmap');   // before init: the canvas chart never mounts
    fixture.detectChanges();
    /** The bounds one cell asks for. */
    const asks = (loMs: number, hiMs: number) => {
      fixture.componentInstance.onHeatmapCell({ tsMs: Date.now(), loMs, hiMs, count: 3 });
      const p = searchTraces.mock.calls.at(-1)![0];
      return [p.minDurationMs, p.maxDurationMs];
    };
    return { fixture, asks };
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('asks the first cell of OTel\'s default bounds, (−∞, 0], for the traces that took no time', () => {
    const { fixture, asks } = boot();
    expect(asks(0, 0)).toEqual([0, 0]);
    fixture.destroy();
  });

  it('asks the whole milliseconds around any other cell, never a minimum above the maximum', () => {
    const { fixture, asks } = boot();
    expect(asks(0, 5)).toEqual([0, 5]);
    expect(asks(2.5, 7.5)).toEqual([2, 8]);
    expect(asks(0, 0.004)).toEqual([0, 1]);
    expect(asks(10_000, Number.POSITIVE_INFINITY)).toEqual([10_000, undefined]);
    // A histogram of something else than a duration may have cells below 0: still no refusal.
    expect(asks(-5, -3)).toEqual([0, 0]);
    fixture.destroy();
  });
});
