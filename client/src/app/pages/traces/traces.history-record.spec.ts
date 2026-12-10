import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';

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

  function boot() {
    recorded = [];
    const api: Partial<ApiService> = {
      streamTraceList:  () => NEVER as any,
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
        { provide: AuthService, useValue: { isAdmin: signal(false) } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    return fixture.componentInstance as any;
  }

  it('records a single status code as its TraceQL predicate', () => {
    const c = boot();
    c.filterHttpStatus = '500';
    c.applyFilters();
    expect(recorded).toEqual([{ query: '{ .http.status_code = 500 }', scope: 'traces' }]);
  });

  it('records it beside the other fields, in the bar\'s order', () => {
    const c = boot();
    c.filterService    = 'checkout';
    c.filterHttpStatus = '404';
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ service = "checkout" && .http.status_code = 404 }']);
  });

  it('still records nothing for a status bucket, which has no single-value form', () => {
    const c = boot();
    c.filterService    = 'checkout';
    c.filterHttpStatus = '5xx';
    c.applyFilters();
    expect(recorded).toEqual([]);
  });

  // The list applies every duration bound it is sent (D7), while the history's TraceQL spells one
  // only as a whole number of milliseconds above 0. A search with a bound it leaves out would be
  // recorded wider than it ran: it is not recorded. A minimum of 0 bounds nothing, so leaving it
  // out is exact, and a whole number above 0 is spelled as before.
  it('records nothing for a duration bound the query cannot spell yet', () => {
    for (const [min, max] of [[null, 0.5], [0.5, null], [null, 0], [-5, null], [null, -5]] as const) {
      const c = boot();
      c.filterService       = 'checkout';
      c.filterMinDurationMs = min;
      c.filterMaxDurationMs = max;
      c.applyFilters();
      expect({ min, max, recorded }).toEqual({ min, max, recorded: [] });
      TestBed.resetTestingModule();
    }
  });

  // The list refuses a minimum above the maximum, and a bound above the longest a span can last —
  // 9223372036854.775807 ms, long.MaxValue nanoseconds (D7). Recorded, such a search would replay as
  // an empty list, not as the refusal. A minimum equal to the maximum, or a bound at the longest, is
  // a search like any other.
  it('records nothing for a search the list refuses: a minimum above the maximum, a bound above the longest', () => {
    for (const [min, max] of [[5, 2], [1e20, null], [null, 9_223_372_036_855]] as const) {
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
    expect(recorded.map(r => r.query)).toEqual(['{ duration >= 5ms && duration <= 5ms }']);
    TestBed.resetTestingModule();

    c = boot();
    c.filterMaxDurationMs = 9_223_372_036_854;
    c.applyFilters();
    expect(recorded.map(r => r.query)).toEqual(['{ duration <= 9223372036854ms }']);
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
