import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideRouter } from '@angular/router';
import { NEVER, Observable, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { EventsComponent } from './events';
import { ApiService } from '../../core/services/api.service';
import { EventDto, EventQueryParams } from '../../core/models/event.model';

/**
 * Older rows are read on a scroll. Fifty rows of 17px are 850px, so on a tall window the first
 * page leaves nothing to scroll, and the page has to ask for the next one itself.
 */
describe('Events page — a page of rows that does not fill the list', () => {
  let searches: EventQueryParams[];

  /** The page on a list `height` px high; `page(n)` is the answer to the n-th search. */
  const open = async (height: number, page: (n: number, size: number) => EventDto[]) => {
    searches = [];
    vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockReturnValue(height);
    const api: Partial<ApiService> = {
      streamEvents: ((q: EventQueryParams): Observable<EventDto> => {
        searches.push(q);
        return of(...page(searches.length - 1, q.count!));
      }) as ApiService['streamEvents'],
      streamLive: () => NEVER,
      aggregate: () => NEVER,
      streamEventCounts: () => NEVER,
      getServiceNames: () => of([]),
      recordSearch: () => of(undefined as void),
    };
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideRouter([]), { provide: ApiService, useValue: api }],
    });
    TestBed.overrideComponent(EventsComponent, { set: { template: '<div #eventsScroll></div>', imports: [] } });
    const fixture = TestBed.createComponent(EventsComponent);
    for (let i = 0; i < 6; i++) await fixture.whenStable();
    return fixture.componentInstance;
  };

  const rows = (from: number, count: number): EventDto[] => Array.from({ length: count }, (_, i) => ({
    id: `e${from + i}`, '@t': new Date(2026, 9, 19, 12, 0, 0).toISOString(), '@mt': 'm', '@l': 'Information', '@service': 's',
  }) as unknown as EventDto);

  afterEach(() => {
    vi.restoreAllMocks();
    TestBed.resetTestingModule();
    localStorage.clear();
  });

  it('asks for the next page until the list can be scrolled', async () => {
    const page = await open(1900, (n, size) => rows(n * size, size));
    expect(page.store.events().length).toBe(150);            // 50 → 850px, 100 → 1700px, 150 → 2550px
    expect(searches.map(q => q.afterId)).toEqual([undefined, 'e49', 'e99']);
  });

  it('asks for nothing more when the first page is taller than the list', async () => {
    const page = await open(690, (n, size) => rows(n * size, size));
    expect(page.store.events().length).toBe(50);
    expect(searches.length).toBe(1);
  });

  it('stops at the end of the log', async () => {
    const page = await open(1900, (n, size) => rows(n * size, n === 0 ? size : 3));
    expect(page.store.events().length).toBe(53);
    expect(searches.length).toBe(2);
  });

  it('does not ask again after a page that brought nothing new', async () => {
    const page = await open(1900, (_, size) => rows(0, size));
    expect(page.store.events().length).toBe(50);
    expect(searches.length).toBe(2);
  });
});
