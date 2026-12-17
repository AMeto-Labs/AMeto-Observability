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
 * The Traces page's Alert button hands the rule editor the search on screen: in TraceQL mode the
 * query as typed, in Filter mode its fields spelled as TraceQL — with the mode, the span name, which
 * the bar matched as a part of a name and TraceQL compares whole, and the fields the query leaves out.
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
      streamTraceList:  () => NEVER as any,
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

  it('hands over the Filter mode\'s search as TraceQL, and the name it matched as a part', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.filterService = 'checkout';
    c.filterName = 'pay';
    c.filterStatus = 'Error';
    c.filterHttpStatus = '5xx';
    fixture.detectChanges();
    (el.querySelector('.btn-alert') as HTMLButtonElement).click();

    expect(toEditor()).toEqual([{ queryParams: {
      from: 'traces', mode: 'filter',
      q: '{ service = "checkout" && status = error && name = "pay" && .http.status_code >= 500 && .http.status_code < 600 }',
      inexact: 'pay', dropped: null,
    } }]);
  });

  it('hands over a service and a name of any characters', () => {
    const { fixture, c, el, toEditor } = boot(true);
    c.filterService = 'a"b\'c`d';
    c.filterName = 'pay\\';
    c.filterStatus = 'Error';
    fixture.detectChanges();
    (el.querySelector('.btn-alert') as HTMLButtonElement).click();
    expect(toEditor()).toEqual([{ queryParams: { from: 'traces', mode: 'filter', q: '{ service = "a\\"b\'c`d" && status = error && name = "pay\\\\" }', inexact: 'pay\\', dropped: null } }]);
  });

  // TEMPORARY, as the spelling of a duration is (traceqlFromFilters): the list applies "at most 0" and a
  // part of a millisecond (D7), which the hand-over does not write yet. The query is wider than the
  // search by such a bound — it is named, and the editor says so.
  it('names a duration bound it cannot carry over yet, which the query leaves out', () => {
    for (const [min, max, q, dropped] of [
      [null, 0.5, '{ service = "checkout" }', 'max'],
      [null, 0,   '{ service = "checkout" }', 'max'],
      [0.5,  null, '{ service = "checkout" }', 'min'],
      [200,  0.5, '{ service = "checkout" && duration >= 200ms }', 'max'],
      [0.5,  0,   '{ service = "checkout" }', 'min,max'],
    ] as const) {
      const { fixture, c, el, toEditor } = boot(true);
      c.filterService = 'checkout';
      c.filterMinDurationMs = min;
      c.filterMaxDurationMs = max;
      fixture.detectChanges();
      (el.querySelector('.btn-alert') as HTMLButtonElement).click();
      expect({ min, max, sent: toEditor() })
        .toEqual({ min, max, sent: [{ queryParams: { from: 'traces', mode: 'filter', q, inexact: null, dropped } }] });
      TestBed.resetTestingModule();
      vi.restoreAllMocks();
    }
  });

  it('carries whole milliseconds over, and leaves out a minimum of 0 without a word: it bounds nothing', () => {
    for (const [min, max, q] of [
      [0,   null, '{ service = "checkout" }'],
      [0,   900,  '{ service = "checkout" && duration <= 900ms }'],
      [250, 1000, '{ service = "checkout" && duration >= 250ms && duration <= 1000ms }'],
    ] as const) {
      const { fixture, c, el, toEditor } = boot(true);
      c.filterService = 'checkout';
      c.filterMinDurationMs = min;
      c.filterMaxDurationMs = max;
      fixture.detectChanges();
      (el.querySelector('.btn-alert') as HTMLButtonElement).click();
      expect({ min, max, sent: toEditor() })
        .toEqual({ min, max, sent: [{ queryParams: { from: 'traces', mode: 'filter', q, inexact: null, dropped: null } }] });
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
    expect(toEditor()).toEqual([{ queryParams: { from: 'traces', mode: 'filter', q: null, inexact: null, dropped: null } }]);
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
    expect(recorded).toEqual(['{ service = "check\\"out" && duration <= 900ms }']);

    // A bound the query does not spell: it would be wider than the search — no entry.
    c.filterMaxDurationMs = 0.5;
    c.applyFilters();
    expect(recorded).toHaveLength(1);
  });
});
