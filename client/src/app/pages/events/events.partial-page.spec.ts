import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideRouter } from '@angular/router';
import { EMPTY, NEVER, Observable, concat, from, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';

import { EventsStore } from './store/events.store';
import { ApiService } from '../../core/services/api.service';
import { EventDto, EventQueryParams } from '../../core/models/event.model';

/**
 * A search may end in an error after its rows: the server ran out of time, or a subquery had more
 * values than it may use. The second says so after EVERY page, so a full page must not end the list.
 */
describe('Events store — a page that ends in an error', () => {
  const Reason = 'Results shown are partial: the subquery has more than 10,000 values.';
  let store: InstanceType<typeof EventsStore>;
  let pages: number[];
  let searches: EventQueryParams[];
  /** Whether every page ends in the reason, or the first one alone. */
  let everyPage: boolean;
  /** What a page ends in. */
  let reason: string;
  /** No answer comes to a search from now on. */
  let held: boolean;

  beforeEach(() => {
    pages = [];
    searches = [];
    let id = 0;
    const page = (count: number): Observable<EventDto> => concat(
      from(Array.from({ length: count }, () => {
        id++;
        return { id: `e${id}`, '@t': new Date(Date.UTC(2026, 0, 1) - id * 1000).toISOString() } as unknown as EventDto;
      })),
      everyPage || searches.length === 1 ? throwError(() => new Error(reason)) : EMPTY);
    held = false;
    everyPage = true;
    reason = Reason;
    const api: Partial<ApiService> = {
      streamEvents: ((q: EventQueryParams) => { searches.push(q); return held ? NEVER : page(pages.shift() ?? 0); }) as ApiService['streamEvents'],
      streamLive: () => NEVER,
      streamEventCounts: () => NEVER,
      aggregate: () => NEVER,
      getEventGroups: () => NEVER,
      getServiceNames: () => of([]),
      recordSearch: () => of(undefined as void),
    };
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideRouter([]), { provide: ApiService, useValue: api }, EventsStore],
    });
    store = TestBed.inject(EventsStore);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    localStorage.clear();
  });

  it('goes on after a full page, keeps the reason, and stops at a short one', () => {
    const size = store.pageSize();
    pages = [size, size, 3];

    store.loadEvents();
    expect([store.events().length, store.hasMore(), store.loading()]).toEqual([size, true, false]);

    store.loadMore();
    expect([store.events().length, store.hasMore(), store.loadingMore()]).toEqual([2 * size, true, false]);
    expect(searches[1].afterId).toBe(`e${size}`);

    store.loadMore();
    expect([store.events().length, store.hasMore()]).toEqual([2 * size + 3, false]);
    expect(store.error()).toBe(Reason);
  });

  it.each([
    ['keeps the reason of its first page', 'Results shown are partial: a pattern ran out of time on some values.', true],
    ['keeps that its first page ran out of time', 'Search exceeded its 60s budget. Results shown are partial.', true],
    ['drops a failure of its first page', 'The search failed.', false],
  ])('%s when a whole one is added to it', (_, said, stays) => {
    const size = store.pageSize();
    pages = [size, 3];
    everyPage = false;
    reason = said;

    store.loadEvents();
    expect(store.error()).toBe(said);
    store.loadMore();
    expect([store.events().length, store.hasMore()]).toEqual([size + 3, false]);
    expect(store.error()).toBe(stays ? said : null);

    pages = [size];
    store.applyFilter('Path = 1');
    expect(store.error()).toBeNull();
  });

  it.each([
    ['a new search', (s: typeof store) => s.applyFilter('Path = 1'), true],
    ['a table', (s: typeof store) => s.applyFilter('select count(*) from events'), false],
    ['the groups', (s: typeof store) => s.setView('groups'), false],
    ['a tail', (s: typeof store) => s.toggleLive(), false],
  ])('is no longer loading more once %s took the place of the list', (_, ask, list) => {
    const size = store.pageSize();
    pages = [size, size, size];
    store.loadEvents();
    held = true;
    store.loadMore();
    expect(store.loadingMore()).toBe(true);

    held = false;
    ask(store);
    expect(store.loadingMore()).toBe(false);
    if (!list) return;
    store.loadMore();
    expect(store.events().length).toBe(2 * size);
  });
});
