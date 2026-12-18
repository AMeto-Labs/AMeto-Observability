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
 * Alerts-from-traces): in TraceQL mode the query as typed; in Filter mode its fields spelled as
 * TraceQL — the root's fields with the root test, so the rule counts the traces the list shows — with
 * what the rule counts, the service and the status the editor's words name, a name made of the
 * fields, and a minimum long enough to widen the window. A search the list refuses opens no editor.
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
        { provide: AuthService, useValue: { isAdmin: signal(admin) } },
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

  /** The editor's address for a Filter mode search: what the button adds to the query and what it counts. */
  const filterMode = (q: string | null, more: Record<string, string | null> = {}) => ({ queryParams: {
    from: 'traces', mode: 'filter', q, counts: 'traces', service: null, status: null, name: null, min: null, ...more,
  } });

  /** Alert pressed over the given fields. */
  function alertOver(fields: Record<string, unknown>) {
    const page = boot(true);
    Object.assign(page.c, fields);
    page.fixture.detectChanges();
    (page.el.querySelector('.btn-alert') as HTMLButtonElement).click();
    return page;
  }

  it('hands over the root\'s fields with the root test: the rule counts the traces the list shows', () => {
    const { toEditor } = alertOver({ filterName: 'pay', filterMinDurationMs: 200, filterHttpStatus: '5xx' });
    expect(toEditor()).toEqual([filterMode(
      '{ nestedSetParent < 0 && name =~ ".*pay.*" && duration >= 200ms && .http.status_code >= 500 && .http.status_code < 600 }',
      { name: 'Traces: “pay”, ≥ 200 ms, 5xx' })]);
  });

  it('hands over the status beside the root\'s fields, for the editor to say that it is the root\'s', () => {
    const { toEditor } = alertOver({ filterName: 'pay', filterStatus: 'Error' });
    expect(toEditor()).toEqual([filterMode('{ nestedSetParent < 0 && status = error && name =~ ".*pay.*" }',
      { status: 'Error', name: 'Traces: “pay”, Error' })]);
  });

  it('hands over a service without the root test, and the service for the editor to name', () => {
    const { toEditor } = alertOver({ filterService: 'checkout', filterName: 'pay', filterStatus: 'Error', filterHttpStatus: '5xx' });
    expect(toEditor()).toEqual([filterMode(
      '{ service = "checkout" && status = error && name =~ ".*pay.*" && .http.status_code >= 500 && .http.status_code < 600 }',
      { counts: 'spans', service: 'checkout', status: 'Error', name: 'Traces: “pay”, checkout, Error, 5xx' })]);
  });

  it('hands over a service and a name of any characters', () => {
    const { toEditor } = alertOver({ filterService: 'a"b\'c`d', filterName: 'pay\\', filterStatus: 'Error' });
    expect(toEditor()).toEqual([filterMode('{ service = "a\\"b\'c`d" && status = error && name =~ `.*pay\\\\.*` }',
      { counts: 'spans', service: 'a"b\'c`d', status: 'Error', name: 'Traces: “pay\\”, a"b\'c`d, Error' })]);
  });

  it('hands over a service and a name as the list reads them: spaces around them kept, a blank one none', () => {
    let { toEditor } = alertOver({ filterService: ' checkout', filterName: 'pay ' });
    expect(toEditor()).toEqual([filterMode('{ service = " checkout" && name =~ ".*pay .*" }',
      { counts: 'spans', service: ' checkout', name: 'Traces: “pay ”,  checkout' })]);
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    ({ toEditor } = alertOver({ filterService: '  ', filterName: '   ', filterMinDurationMs: 200 }));
    expect(toEditor()).toEqual([filterMode('{ nestedSetParent < 0 && duration >= 200ms }', { name: 'Traces: ≥ 200 ms' })]);
  });

  it('carries every bound the list applies: a part of a millisecond and 0, and a minimum of 0 as the root test alone', () => {
    for (const [min, max, q, name] of [
      [null, 0.5,  '{ nestedSetParent < 0 && duration <= 0.5ms }', 'Traces: ≤ 0.5 ms'],
      [null, 0,    '{ nestedSetParent < 0 && duration <= 0ms }', 'Traces: ≤ 0 ms'],
      [0,    null, '{ nestedSetParent < 0 }', 'Traces: ≥ 0 ms'],
      [0.5,  0.5,  '{ nestedSetParent < 0 && duration >= 0.5ms && duration <= 0.5ms }', 'Traces: 0.5–0.5 ms'],
      [250,  1000, '{ nestedSetParent < 0 && duration >= 250ms && duration <= 1000ms }', 'Traces: 250–1000 ms'],
    ] as const) {
      const { toEditor } = alertOver({ filterMinDurationMs: min, filterMaxDurationMs: max });
      expect({ min, max, sent: toEditor() }).toEqual({ min, max, sent: [filterMode(q, { name })] });
      TestBed.resetTestingModule();
      vi.restoreAllMocks();
    }
    // Beside a service, a minimum of 0 adds nothing.
    const { toEditor } = alertOver({ filterService: 'checkout', filterMinDurationMs: 0 });
    expect(toEditor()).toEqual([filterMode('{ service = "checkout" }', { counts: 'spans', service: 'checkout', name: 'Traces: checkout, ≥ 0 ms' })]);
  });

  it('hands over a minimum past half of the 5 minutes a new rule watches, for the editor to widen the window', () => {
    for (const [min, sent] of [[150_000, null], [150_001, '150001'], [600_000, '600000']] as const) {
      const { toEditor } = alertOver({ filterMinDurationMs: min });
      expect([min, toEditor()[0]!.queryParams!['min']]).toEqual([min, sent]);
      TestBed.resetTestingModule();
      vi.restoreAllMocks();
    }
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

  it('hands over no search when none is set: the rule starts from every span', () => {
    const { el, toEditor } = boot(true);
    (el.querySelector('.btn-alert') as HTMLButtonElement).click();
    expect(toEditor()).toEqual([filterMode(null, { counts: 'spans' })]);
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

  it('records a search in the history in the spelling the Alert button gives it', () => {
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

    // A search the list refuses, as the Alert button takes none: no entry.
    c.filterMinDurationMs = 500;
    c.filterMaxDurationMs = 200;
    c.applyFilters();
    expect(recorded).toHaveLength(3);
  });
});
