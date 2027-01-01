import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';
import { MetricsComponent } from './metrics';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { MetricCatalogDto } from '../../core/models/metric.model';

/**
 * The Metrics page's Alert button hands the rule editor the builder's query — the metric, its
 * aggregation and quantile, the label filter as written and the group-by — in the names the page's
 * own address uses. The expression mode has none to give.
 */
describe('the Metrics page\'s Alert button', () => {
  const histogram: MetricCatalogDto = {
    name: 'http.server.request.duration', type: 'Histogram', unit: 's',
    labelKeys: ['http.route', 'env'], cardinality: 4, lastSeenMs: Date.now(),
  };

  function boot(admin: boolean) {
    const api = {
      getMetricCatalog:   () => of([histogram]),
      getMetricHeatmap:   () => of(null),
      getMetricExemplars: () => of([]),
      queryMetricAgg:     () => of([]),
      queryMetricExpr:    () => of(null),
      getSearchHistory:   () => of([]),
      recordSearch:       () => of(null),
    };
    TestBed.configureTestingModule({
      imports: [MetricsComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(admin), can: () => true } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      ],
    });
    const fixture = TestBed.createComponent(MetricsComponent);
    fixture.componentInstance.viewMode.set('heatmap');   // before init: the canvas chart never mounts
    fixture.detectChanges();                             // ngOnInit: catalog → the histogram → the query
    fixture.detectChanges();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const toEditor = () => navigate.mock.calls.filter(c => (c[0] as unknown[])[0] === '/signals/rules/new').map(c => c[1]);
    return { fixture, c: fixture.componentInstance, el: fixture.nativeElement as HTMLElement, toEditor };
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('is there for an admin only', () => {
    const viewer = boot(false);
    expect(viewer.c.selected()?.name).toBe(histogram.name);
    expect(viewer.el.querySelector('.b-alert')).toBeNull();
    viewer.fixture.destroy();
    TestBed.resetTestingModule();
    expect(boot(true).el.querySelector('.b-alert')).not.toBeNull();
  });

  it('hands over the builder\'s query in the names of the page\'s own address', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.quantile.set(0.99);
    c.groupBy.set(['http.route', 'env']);
    c.filtersRaw.set(' env=prod|staging ');
    fixture.detectChanges();
    (el.querySelector('.b-alert') as HTMLButtonElement).click();

    expect(toEditor()).toEqual([{ queryParams: {
      from: 'metrics', metric: 'http.server.request.duration', agg: 'quantile', q: '0.99',
      by: ['http.route', 'env'], filters: 'env=prod|staging',
    } }]);
    fixture.destroy();
  });

  it('gives no quantile to another aggregation, and nothing it does not have', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.aggregation.set('max');
    fixture.detectChanges();
    (el.querySelector('.b-alert') as HTMLButtonElement).click();
    expect(toEditor()).toEqual([{ queryParams: {
      from: 'metrics', metric: 'http.server.request.duration', agg: 'max', q: null, by: null, filters: null,
    } }]);
    fixture.destroy();
  });

  it('has nothing to hand over in the expression mode', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.mode.set('expr');
    fixture.detectChanges();
    expect(el.querySelector('.b-alert')).toBeNull();
    c.createAlert();
    expect(toEditor()).toEqual([]);
    fixture.destroy();
  });
});
