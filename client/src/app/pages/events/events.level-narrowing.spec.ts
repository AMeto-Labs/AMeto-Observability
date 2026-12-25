import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideRouter } from '@angular/router';
import { NEVER, Observable, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach } from 'vitest';

import { EventsStore } from './store/events.store';
import { ApiService } from '../../core/services/api.service';
import { EventDto, LEVELS } from '../../core/models/event.model';

/**
 * `levels=` goes to the server beside the filter and restricts EVERY row, so the page may send it
 * only for a level clause that does the same. `@l = 'Error' or Elapsed > 1000` was sent with
 * `levels=Error`, and every slow request that was not an error was missing from the answer — from
 * the page, from the next one, and from the live tail.
 */
describe('Events — the levels sent to the server never narrow the filter', () => {
  const EITHER = "@l = 'Error' or Elapsed > 1000";

  let store: InstanceType<typeof EventsStore>;
  let sent: { how: 'page' | 'tail'; filter?: string; levels?: string }[];

  const row: EventDto = { '@t': '2026-10-01T09:00:00.0000000Z', '@mt': 'slow', '@l': 'Information', id: '1' };

  beforeEach(() => {
    sent = [];
    const api: Partial<ApiService> = {
      streamEvents: (p = {}): Observable<EventDto> => {
        sent.push({ how: 'page', filter: p.filter, levels: p.levels });
        return of(...Array.from({ length: p.count ?? 1 }, (_, i) => ({ ...row, id: `${sent.length}-${i}` })));
      },
      streamLive: (p = {}) => {
        sent.push({ how: 'tail', filter: p.filter, levels: p.levels });
        return NEVER;
      },
      aggregate: () => NEVER,
      streamEventCounts: () => NEVER,
      getServiceNames: () => of([]),
      recordSearch: () => of(undefined as void),
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        EventsStore,
      ],
    });
    store = TestBed.inject(EventsStore);
    sent = [];
  });

  afterEach(() => TestBed.resetTestingModule());

  it('a level clause beside an or is sent in the filter alone: page, next page and tail', () => {
    store.applyFilter(EITHER);
    store.loadMore();
    store.toggleLive();
    expect(sent).toEqual([
      { how: 'page', filter: EITHER, levels: undefined },
      { how: 'page', filter: EITHER, levels: undefined },
      { how: 'tail', filter: EITHER, levels: undefined },
    ]);
  });

  it('a level clause that constrains every row is still sent', () => {
    store.applyFilter("@l in ['Error', 'Fatal'] and Elapsed > 1000");
    store.toggleLive();
    expect(sent.map(s => s.levels)).toEqual(['Error,Fatal', 'Error,Fatal']);
  });

  it('the chips and the button say what is selected: every level', () => {
    store.applyFilter(EITHER);
    expect(store.activeLevels()).toEqual(new Set<string>(LEVELS));
    expect(store.levelsLabel()).toBe('All levels');
    expect(store.restrictionCount()).toBe(0);
  });

  it('a level picked over an or restricts the whole of it, and is let go without a trace of itself', () => {
    store.applyFilter(EITHER);
    store.setLevels(new Set(['Fatal']));
    expect(sent.at(-1)).toEqual({ how: 'page', filter: `@l = 'Fatal' and (${EITHER})`, levels: 'Fatal' });
    store.toggleAllLevels();
    expect(sent.at(-1)).toEqual({ how: 'page', filter: `(${EITHER})`, levels: undefined });
  });

  it('a condition added to a filter with a level keeps the level selected, and lets it be picked anew', () => {
    store.applyFilter("(@l = 'Error' and Region = 'eu') and UserId = 5");
    expect(store.levelsLabel()).toBe('Error');
    store.setLevels(new Set(['Fatal']));
    expect(sent).toEqual([
      { how: 'page', filter: "(@l = 'Error' and Region = 'eu') and UserId = 5", levels: 'Error' },
      { how: 'page', filter: "@l = 'Fatal' and (Region = 'eu') and UserId = 5", levels: 'Fatal' },
    ]);
  });

  it('the filter sheet applied as it opened leaves the filter as it stood', () => {
    store.applyFilter(EITHER);
    store.applyFilterSheet({
      preset: '1d', from: '', to: '', levels: new Set(store.activeLevels()), services: new Set(),
      pageSize: store.pageSize(), wrap: false,
    });
    expect(sent.at(-1)).toEqual({ how: 'page', filter: EITHER, levels: undefined });
  });

  /**
   * The rows on screen answer the APPLIED filter. A level still being typed belongs to no request
   * until it is applied: sent with the next page, it left that page with errors alone under a
   * first page that had every level.
   */
  describe('a level typed and not applied', () => {
    const DRAFT = "@l = 'Error'";
    const everyLevel = { how: 'page', filter: undefined, levels: undefined };

    beforeEach(() => store.loadEvents());

    it('does not narrow the next page', () => {
      store.setFilterInput(DRAFT);
      store.loadMore();
      expect(sent).toEqual([everyLevel, everyLevel]);
    });

    it('does not narrow the list moved to a bar of the chart, nor the newer rows above it', () => {
      store.setFilterInput(DRAFT);
      store.jumpTo(Date.now() - 2 * 3_600_000);
      store.loadNewer();
      expect(sent).toEqual([everyLevel, everyLevel, everyLevel]);
    });

    it('does not narrow the list loaded again by the page size or the time range', () => {
      store.setFilterInput(DRAFT);
      store.setPageSize(100);
      store.setTimePreset('7d');
      expect(sent).toEqual([everyLevel, everyLevel, everyLevel]);
    });

    it('does not replace the level that is applied', () => {
      store.applyFilter("@l = 'Fatal'");
      store.setFilterInput(DRAFT);
      store.loadMore();
      store.setPageSize(100);
      const fatal = { how: 'page', filter: "@l = 'Fatal'", levels: 'Fatal' };
      expect(sent).toEqual([everyLevel, fatal, fatal, fatal]);
    });

    it('still shows in the chips, which edit the draft', () => {
      store.setFilterInput(DRAFT);
      expect(store.levelsLabel()).toBe('Error');
    });

    it.each<[string, () => void]>([
      ['the search box', () => store.search()],
      ['the service picker', () => store.setServices(new Set(['api']))],
      ['the level picker', () => store.toggleLevel('Fatal')],
      ['the filter sheet', () => store.applyFilterSheet({
        preset: '1d', from: '', to: '', levels: new Set(store.activeLevels()), services: new Set(),
        pageSize: store.pageSize(), wrap: false,
      })],
    ])('is sent once %s applies it, in the filter and beside it', (_, apply) => {
      store.setFilterInput(DRAFT);
      apply();
      expect(sent).toHaveLength(2);
      expect(sent[1].filter).toBe(store.filterInput());
      expect(sent[1].levels?.split(',')).toContain('Error');
    });
  });
});
