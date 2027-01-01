import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanQueryParams } from '../../core/models/span.model';

/**
 * A filter-bar search with an HTTP status IS recorded in the search history (PR #107 review,
 * pre-existing). `synthesizeTraceql` refuses to record a status it cannot spell as one value —
 * the '2xx' / '4xx' / '5xx' bucket picks — and tested that with `/^d+$/`, which matches a run of
 * the LETTER d: every status, '500' included, was refused, so no search touching the field ever
 * reached the history. Reverted (`/^d+$/`): nothing is recorded for '500'.
 */

class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

describe('traces filter bar — what a search records in the history', () => {
  let recorded: { query: string; scope: string }[];
  /** The status of every list asked for, in order. */
  let statuses: (string | undefined)[];

  function boot() {
    configure();
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    return fixture.componentInstance as any;
  }

  /** The page opened at an address: it reads its fields off the root route's as it starts. */
  async function bootAt(url: string) {
    configure();
    await TestBed.inject(Router).navigateByUrl(url);
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    return { page: fixture.componentInstance as any, asked: statuses };
  }

  function configure() {
    recorded = [];
    statuses = [];
    const api: Partial<ApiService> = {
      streamTraceList:  ((p: SpanQueryParams) => { statuses.push(p.status); return NEVER; }) as any,
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     ((query: string, scope: string) => { recorded.push({ query, scope }); return NEVER; }) as any,
      getTrace:         () => NEVER as any,
      getTraceLogs:     () => NEVER as any,
    };

    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        // The Alert button asks whether the user is an admin; these pages are read as a viewer.
        { provide: AuthService, useValue: { isAdmin: signal(false), can: () => true } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
  }

  // The root's code, as the list reads it: with the root test, as the Alert button spells it.
  it('records a single status code as its TraceQL predicate', () => {
    const c = boot();
    c.filterHttpStatus = '500';
    c.applyFilters();
    expect(recorded).toEqual([{ query: '{ nestedSetParent < 0 && .http.status_code = 500 }', scope: 'traces' }]);
  });

  it('records it beside the other fields, in the bar\'s order', () => {
    const c = boot();
    c.filterService    = 'checkout';
    c.filterHttpStatus = '404';
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ service = "checkout" && .http.status_code = 404 }']);
  });

  it('records nothing for a code the list refuses', () => {
    for (const http of ['600', '99', '5000', 'abc']) {
      const c = boot();
      c.filterService    = 'checkout';
      c.filterHttpStatus = http;
      c.applyFilters();
      expect({ http, recorded }).toEqual({ http, recorded: [] });
      TestBed.resetTestingModule();
    }
  });

  it('still records nothing for a status bucket, which has no single-value form', () => {
    const c = boot();
    c.filterService    = 'checkout';
    c.filterHttpStatus = '5xx';
    c.applyFilters();
    expect(recorded).toEqual([]);
  });

  // The list applies every duration bound it is sent (D7), and the history spells each as the Alert
  // button does, as the page sends it: a part of a millisecond, and 0. A negative one the list
  // refuses: recorded, it would replay as an empty list, not as the refusal.
  it('records every duration bound the list applies, and none it refuses', () => {
    for (const [min, max, query] of [
      [null, 0.5, '{ service = "checkout" && duration <= 0.5ms }'],
      [0.5, null, '{ service = "checkout" && duration >= 0.5ms }'],
      [null, 0,   '{ service = "checkout" && duration <= 0ms }'],
      [-5, null,  null],
      [null, -5,  null],
    ] as const) {
      const c = boot();
      c.filterService       = 'checkout';
      c.filterMinDurationMs = min;
      c.filterMaxDurationMs = max;
      c.applyFilters();
      expect({ min, max, recorded: recorded.map(r => r.query) }).toEqual({ min, max, recorded: query ? [query] : [] });
      TestBed.resetTestingModule();
    }
  });

  // The list refuses a minimum above the maximum — as it rounds them, to whole nanoseconds, so two
  // bounds inside one nanosecond too — and a bound above the longest a span can last —
  // 9223372036854.775807 ms, long.MaxValue nanoseconds (D7). Recorded, such a search would replay as
  // an empty list, not as the refusal. A minimum equal to the maximum, or a bound at the longest, is
  // a search like any other.
  it('records nothing for a search the list refuses: a minimum above the maximum, a bound above the longest', () => {
    for (const [min, max] of [[5, 2], [1.0000001, 1.0000002], [1e20, null], [null, 9_223_372_036_855]] as const) {
      const c = boot();
      c.filterService       = 'checkout';
      c.filterMinDurationMs = min;
      c.filterMaxDurationMs = max;
      c.applyFilters();
      expect({ min, max, recorded }).toEqual({ min, max, recorded: [] });
      TestBed.resetTestingModule();
    }

    let c = boot();
    c.filterMinDurationMs = 5;
    c.filterMaxDurationMs = 5;
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ nestedSetParent < 0 && duration >= 5ms && duration <= 5ms }']);
    TestBed.resetTestingModule();

    c = boot();
    c.filterMaxDurationMs = 9_223_372_036_854;
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ nestedSetParent < 0 && duration <= 9223372036854ms }']);
  });

  // The address hands the page a status as it stands, and the list reads three names, in any case. A
  // search with any other is sent all the same — the refusal is the list's, and the banner shows it —
  // but recorded it read `status = abc`, which TraceQL took for unset: the replay found other spans.
  it('records nothing for a status the list refuses, and one of its three names in any case', () => {
    for (const status of ['abc', 'err', '2', 'Ok, Error', 'errors', 'not ok']) {
      const c = boot();
      c.filterService = 'checkout';
      c.filterStatus  = status;
      c.applyFilters();
      expect({ status, recorded }).toEqual({ status, recorded: [] });
      TestBed.resetTestingModule();
    }
    for (const status of ['Error', 'error', 'OK', 'Ok', 'unset', 'UNSET']) {
      const c = boot();
      c.filterStatus = status;
      c.applyFilters();
      expect({ status, recorded: recorded.map(r => r.query) }).toEqual({ status, recorded: [`{ status = ${status.toLowerCase()} }`] });
      TestBed.resetTestingModule();
    }
  });

  it('a status off the address that the list refuses is still asked for, and not recorded', async () => {
    const { page, asked } = await bootAt('/?status=abc');
    expect(page.filterStatus).toBe('abc');
    page.applyFilters();
    expect(asked.at(-1)).toBe('abc');
    expect(recorded).toEqual([]);
    TestBed.resetTestingModule();

    const { page: known, asked: askedKnown } = await bootAt('/?status=error');
    known.applyFilters();
    expect(askedKnown.at(-1)).toBe('Error');
    expect(recorded.map(r => r.query)).toEqual(['{ status = error }']);
    TestBed.resetTestingModule();

    // A blank one is no filter to the list, and none to the history: what is recorded is the rest.
    const { page: blank, asked: askedBlank } = await bootAt('/?status=%20&svc=checkout');
    blank.applyFilters();
    expect(askedBlank.at(-1)).toBeUndefined();
    expect(recorded.map(r => r.query)).toEqual(['{ service = "checkout" }']);
  });

  it('leaves out a minimum of 0, and spells a whole number above 0', () => {
    let c = boot();
    c.filterService       = 'checkout';
    c.filterMinDurationMs = 0;
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ service = "checkout" }']);
    TestBed.resetTestingModule();

    c = boot();
    c.filterService       = 'checkout';
    c.filterMinDurationMs = 250;
    c.filterMaxDurationMs = 1000;
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ service = "checkout" && duration >= 250ms && duration <= 1000ms }']);
  });
});
