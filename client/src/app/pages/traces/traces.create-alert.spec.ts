import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';

/**
 * The Traces page's Alert button hands the rule editor the search on screen (design canvas, «Алерты»,
 * Alerts-from-traces and Alerts-count-traces): in TraceQL mode the query as typed; in Filter mode its
 * fields, for a rule that counts the traces the list shows. A search the list refuses opens no editor.
 */

class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

describe('the Traces page\'s Alert button', () => {
  function boot(admin: boolean) {
    const api: Partial<ApiService> = {
      streamTraceList:  vi.fn(() => NEVER as any),
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         () => NEVER as any,
      getTraceLogs:     () => NEVER as any,
    };
    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(admin), can: () => true } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    /** What the button asked for — the page's own address updates go through navigate too. */
    const toEditor = () => navigate.mock.calls.filter(c => (c[0] as unknown[])[0] === '/signals/rules/new').map(c => c[1]);
    return { fixture, c: fixture.componentInstance as any, el: fixture.nativeElement as HTMLElement, toEditor };
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('is there for an admin only: rules are an admin\'s to make', () => {
    expect(boot(false).el.querySelector('.btn-alert')).toBeNull();
    TestBed.resetTestingModule();
    expect(boot(true).el.querySelector('.btn-alert')).not.toBeNull();
  });

  /** The editor's address for a Filter mode search: its fields, under the names they have in this page's own. */
  const filterMode = (fields: Record<string, string> = {}) => ({ queryParams: {
    from: 'traces', mode: 'filter', svc: null, name: null, status: null, http: null, min: null, max: null, ...fields,
  } });

  /** Alert pressed over the given fields. */
  function alertOver(fields: Record<string, unknown>) {
    const page = boot(true);
    Object.assign(page.c, fields);
    page.fixture.detectChanges();
    (page.el.querySelector('.btn-alert') as HTMLButtonElement).click();
    return page;
  }

  it('hands over the fields of the search, each as it is', () => {
    const { toEditor } = alertOver({
      filterService: 'checkout', filterName: 'pay', filterStatus: 'Error', filterMinDurationMs: 200, filterMaxDurationMs: 900, filterHttpStatus: '5xx',
    });
    expect(toEditor()).toEqual([filterMode({ svc: 'checkout', name: 'pay', status: 'Error', min: '200', max: '900', http: '5xx' })]);
  });

  it('hands over a service and a name of any characters, spaces around them too', () => {
    const { toEditor } = alertOver({ filterService: ' a"b\'c`d', filterName: 'pay\\ ' });
    expect(toEditor()).toEqual([filterMode({ svc: ' a"b\'c`d', name: 'pay\\ ' })]);
  });

  it('carries every bound the list applies: a part of a millisecond, and 0', () => {
    for (const [min, max] of [[null, 0.5], [null, 0], [0, null], [0.5, 0.5], [1e-7, 600_000]] as const) {
      const { toEditor } = alertOver({ filterMinDurationMs: min, filterMaxDurationMs: max });
      const sent = { ...(min === null ? {} : { min: String(min) }), ...(max === null ? {} : { max: String(max) }) };
      expect({ min, max, sent: toEditor() }).toEqual({ min, max, sent: [filterMode(sent)] });
      TestBed.resetTestingModule();
      vi.restoreAllMocks();
    }
  });

  // The rule's link back to the traces it counted is made of the same names.
  it('names the fields as its own address does', () => {
    const { c, toEditor } = alertOver({
      filterService: 'checkout', filterName: 'pay', filterStatus: 'Ok', filterMinDurationMs: 0.5, filterMaxDurationMs: 900, filterHttpStatus: '404',
    });
    const { from, mode, ...fields } = toEditor()[0]!.queryParams!;
    expect([from, mode]).toEqual(['traces', 'filter']);
    c.applyFilters();
    const own = (TestBed.inject(Router).navigate as unknown as { mock: { calls: [unknown[], { queryParams: Record<string, unknown> }][] } }).mock.calls
      .filter(([to]) => to[0] !== '/signals/rules/new').at(-1)![1].queryParams;
    expect(own).toMatchObject(fields);
  });

  // A rule of such a search would count 0 for ever. Alert runs it as Apply does, and the page says why
  // in its own words — the server's, for a bound it refuses (TraceListFilterBoundTests).
  it('runs a search the list refuses, as Apply does, and opens no editor', () => {
    for (const fields of [
      { filterMinDurationMs: 500, filterMaxDurationMs: 200 },
      { filterMinDurationMs: 1.0000001, filterMaxDurationMs: 1.0000002 },
      { filterMinDurationMs: -5 },
      { filterMaxDurationMs: 9_223_372_036_855 },
      { filterStatus: 'Eror' },
      { filterHttpStatus: '6xx' },
      { filterService: 'checkout', filterHttpStatus: 'teapot' },
    ]) {
      const { c, toEditor } = boot(true);
      const apply = vi.spyOn(c, 'applyFilters');
      const list = TestBed.inject(ApiService).streamTraceList as unknown as { mock: { calls: unknown[] } };
      const searches = list.mock.calls.length;
      Object.assign(c, fields);
      c.createAlert();
      expect({ fields, sent: toEditor(), applied: apply.mock.calls.length, searched: list.mock.calls.length > searches })
        .toEqual({ fields, sent: [], applied: 1, searched: true });
      TestBed.resetTestingModule();
      vi.restoreAllMocks();
    }
  });

  it('hands over a TraceQL search as typed', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.toggleTraceQL();
    c.traceqlInput = '  { .http.route = "/pay" && duration > 2s }  ';
    fixture.detectChanges();
    (el.querySelector('.traceql-bar .btn-alert') as HTMLButtonElement).click();

    expect(toEditor()).toEqual([{ queryParams: { from: 'traces', q: '{ .http.route = "/pay" && duration > 2s }' } }]);
  });

  it('hands over no field when none is set: the rule starts from every trace', () => {
    const { el, toEditor } = boot(true);
    (el.querySelector('.btn-alert') as HTMLButtonElement).click();
    expect(toEditor()).toEqual([filterMode()]);
  });

  it('searches by a field of any characters from its menu: its quotes and backslashes escaped, not dropped', () => {
    const { c } = boot(false);
    const ev = new MouseEvent('click');
    for (const [value, query] of [
      ['SELECT "id" FROM t', '{ .db.statement = "SELECT \\"id\\" FROM t" }'],
      ['C:\\new',            '{ .db.statement = "C:\\\\new" }'],
      ['one\ntwo',           '{ .db.statement = "one\\ntwo" }'],
      [42,                   '{ .db.statement = 42 }'],
      [true,                 '{ .db.statement = true }'],
    ] as const) {
      c.openAttrMenu(ev, 'db.statement', value);
      c.attrFind(false);
      expect(c.traceqlInput).toBe(query);
    }
  });

  it('records a search in the history as TraceQL', () => {
    const recorded: string[] = [];
    const { c } = boot(true);
    TestBed.inject(ApiService).recordSearch = ((q: string) => { recorded.push(q); return NEVER; }) as any;
    c.filterService = 'check"out';   // its quote escaped, not dropped
    c.filterMinDurationMs = 0;       // no limit there, and none in the entry
    c.filterMaxDurationMs = 900;
    c.applyFilters();
    // A part of a millisecond, as the list applies it; without a service, the root test.
    c.filterMaxDurationMs = 0.5;
    c.applyFilters();
    c.filterService = '';
    c.applyFilters();
    expect(recorded).toEqual([
      '{ service = "check\\"out" && duration <= 900ms }',
      '{ service = "check\\"out" && duration <= 0.5ms }',
      '{ nestedSetParent < 0 && duration <= 0.5ms }',
    ]);

    // A search the list refuses, of which the Alert button makes no rule either: no entry.
    c.filterMinDurationMs = 500;
    c.filterMaxDurationMs = 200;
    c.applyFilters();
    expect(recorded).toHaveLength(3);
  });
});
