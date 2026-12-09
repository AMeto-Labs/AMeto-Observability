import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';
import { MetricsComponent } from './metrics';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { MetricCatalogDto } from '../../core/models/metric.model';

/**
 * The keys to group by in the Metrics page's own address and in its saved searches: each key whole,
 * a comma in it too, through a reload; an address or a saved search of an earlier build, which
 * joined the keys with commas in one gb, is read as it was written.
 */
describe('the Metrics page\'s group-by in its address', () => {
  const gauge: MetricCatalogDto = {
    name: 'queue.depth', type: 'Gauge', unit: '1',
    labelKeys: ['region,zone', 'route'], cardinality: 4, lastSeenMs: Date.now(),
  };

  function boot(query: Record<string, string | string[]>) {
    const recorded: string[] = [];
    const api = {
      getMetricCatalog:   () => of([gauge]),
      getMetricHeatmap:   () => of(null),
      getMetricExemplars: () => of([]),
      queryMetricAgg:     () => of([]),
      queryMetricExpr:    () => of(null),
      getSearchHistory:   () => of({ pinned: [], recent: [] }),
      recordSearch:       (q: string) => { recorded.push(q); return of(null); },
    };
    TestBed.configureTestingModule({
      imports: [MetricsComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(false) } },
        provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query) } } },
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      ],
    });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(MetricsComponent);
    fixture.componentInstance.viewMode.set('lines');
    fixture.detectChanges();   // ngOnInit: the address → the catalog → the query, which writes the address
    fixture.detectChanges();
    const address = () => {
      const calls = navigate.mock.calls.filter(c => (c[0] as unknown[]).length === 0);
      return (calls.at(-1)?.[1] as { queryParams: Record<string, unknown> } | undefined)?.queryParams;
    };
    return { fixture, c: fixture.componentInstance, address, recorded };
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('reads each by of its address as one key, a comma in it too, and writes them back so', () => {
    const { fixture, c, address } = boot({ metric: 'queue.depth', agg: 'max', by: ['region,zone', 'route'] });
    expect(c.selected()?.name).toBe('queue.depth');
    expect(c.groupBy()).toEqual(['region,zone', 'route']);
    expect(address()).toMatchObject({ metric: 'queue.depth', agg: 'max', by: ['region,zone', 'route'], gb: null });
    fixture.destroy();
  });

  it('reads the gb of an address made before by as it was written, and writes it as by', () => {
    const { fixture, c, address } = boot({ metric: 'queue.depth', agg: 'max', gb: 'region,route' });
    expect(c.groupBy()).toEqual(['region', 'route']);
    expect(address()).toMatchObject({ by: ['region', 'route'], gb: null });
    fixture.destroy();
  });

  it('saves a search with a comma key whole, and one without in the spelling of the rows saved before', () => {
    const { fixture, c, recorded } = boot({ metric: 'queue.depth', agg: 'max' });
    c.groupBy.set(['region,zone', 'route']);
    c.runAndRecord();
    c.groupBy.set(['route', 'pod']);
    c.runAndRecord();
    expect(recorded).toEqual([
      'metric=queue.depth&agg=max&by=region%2Czone&by=route',
      'metric=queue.depth&agg=max&gb=route%2Cpod',
    ]);
    expect(recorded.map(c.historyDisplay)).toEqual([
      'queue.depth · max by region,zone, route',
      'queue.depth · max by route, pod',
    ]);

    // A saved search applied: each key as it was saved.
    c.applyHistoryQuery(recorded[0]);
    expect(c.groupBy()).toEqual(['region,zone', 'route']);
    c.applyHistoryQuery('metric=queue.depth&agg=max&gb=a%2Cb');
    expect(c.groupBy()).toEqual(['a', 'b']);
    fixture.destroy();
  });
});
