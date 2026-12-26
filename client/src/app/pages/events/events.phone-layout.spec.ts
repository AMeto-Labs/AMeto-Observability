import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import {
  NavigationEnd, NavigationStart, Router, provideRouter, type Event as RouterEvent,
} from '@angular/router';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import {
  DAY_SEPARATOR_H, EventsComponent, PHONE_ROW_ESTIMATE, ROW_H, ROW_H_TOUCH, dayOf, isDaySeparator, layerEventId,
  withDaySeparators,
} from './events';
import { ApiService } from '../../core/services/api.service';
import { ViewportService } from '../../core/services/viewport.service';
import { EventDto } from '../../core/models/event.model';

/**
 * The Logs page on a phone (design canvas, "Логи на телефоне"): two-line rows estimated at 60px
 * and measured, and a 24px day separator before the first row of each day that is not today.
 * jsdom lays nothing out, so what is pinned here is what the virtualizer is TOLD — the estimates
 * and the items — and the list the separators are inserted into.
 */

/** 2026-11-05 11:42 local: the day the page is open on. */
const NOW = new Date(2026, 10, 5, 11, 42, 30);

const ev = (id: string, at: Date, service = 'api'): EventDto => ({
  id, '@t': at.toISOString(), '@mt': `event ${id}`, '@l': 'Information', '@service': service,
});

const api: Partial<ApiService> = {
  streamEvents: () => NEVER,
  streamLive: () => NEVER,
  aggregate: () => NEVER,
  streamEventCounts: () => NEVER,
  getServiceNames: () => of([]),
  recordSearch: () => of(undefined as void),
};

/** The ViewportService as a phone, a tablet or a desktop with a mouse. */
const viewport = (phone: boolean, tablet = false, coarse = phone) => ({
  phone: signal(phone), tablet: signal(tablet), coarse: signal(coarse),
});

const mount = async (vp: ReturnType<typeof viewport>, rows: EventDto[]) => {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      provideRouter([]),
      { provide: ApiService, useValue: { ...api, streamEvents: () => of(...rows) } },
      { provide: ViewportService, useValue: vp },
    ],
  });
  TestBed.overrideComponent(EventsComponent, {
    set: { template: '<div #eventsScroll style="height: 300px; overflow: auto"></div>', imports: [] },
  });
  const fixture = TestBed.createComponent(EventsComponent);
  await fixture.whenStable();
  return { fixture, page: fixture.componentInstance };
};

const render = async (vp: ReturnType<typeof viewport>, rows: EventDto[]) => (await mount(vp, rows)).page;

afterEach(() => {
  TestBed.resetTestingModule();
  vi.useRealTimers();
  vi.restoreAllMocks();
  history.replaceState(null, '');
});

describe('dayOf', () => {
  it('writes the local calendar day, zero-padded, of a Date or an ISO instant', () => {
    expect(dayOf(new Date(2026, 0, 7, 23, 59))).toBe('2026-01-07');
    expect(dayOf(new Date(2026, 10, 25, 0, 0).toISOString())).toBe('2026-11-25');
  });
});

describe('withDaySeparators', () => {
  const today = '2026-11-05';

  it('puts a separator before the first row of each new day, none before today', () => {
    const rows = [
      ev('a', new Date(2026, 10, 5, 9, 0)),
      ev('b', new Date(2026, 10, 5, 8, 0)),
      ev('c', new Date(2026, 10, 4, 23, 59)),
      ev('d', new Date(2026, 10, 4, 1, 0)),
      ev('e', new Date(2026, 10, 2, 12, 0)),
    ];
    const items = withDaySeparators(rows, today);
    expect(items.map(i => isDaySeparator(i) ? `[${i.date}]` : i.id))
      .toEqual(['a', 'b', '[2026-11-04]', 'c', 'd', '[2026-11-02]', 'e']);
    expect(items.filter(isDaySeparator).map(i => i.id)).toEqual(['day:2026-11-04', 'day:2026-11-02']);
  });

  it('heads a list whose first row is not from today', () => {
    const items = withDaySeparators([ev('x', new Date(2026, 10, 3, 10, 0))], today);
    expect(items.map(i => isDaySeparator(i) ? `[${i.date}]` : i.id)).toEqual(['[2026-11-03]', 'x']);
  });

  it('names no day the reader is told already, whichever it is', () => {
    const rows = [ev('x', new Date(2026, 10, 3, 10, 0)), ev('y', new Date(2026, 10, 2, 10, 0))];
    expect(withDaySeparators(rows, '2026-11-03').map(i => isDaySeparator(i) ? `[${i.date}]` : i.id))
      .toEqual(['x', '[2026-11-02]', 'y']);
  });

  it('gives a day headed twice two keys: a straggler of yesterday among the first rows of today', () => {
    const rows = [
      ev('a', new Date(2026, 10, 5, 0, 0, 2)),
      ev('late', new Date(2026, 10, 4, 23, 59, 59)),
      ev('b', new Date(2026, 10, 5, 0, 0, 1)),
      ev('c', new Date(2026, 10, 4, 23, 59, 58)),
    ];
    const items = withDaySeparators(rows, today);
    expect(items.map(i => isDaySeparator(i) ? `[${i.date}]` : i.id))
      .toEqual(['a', '[2026-11-04]', 'late', '[2026-11-05]', 'b', '[2026-11-04]', 'c']);
    expect(new Set(items.map(i => i.id)).size).toBe(items.length);
  });

  it('is the rows themselves for an empty list', () => {
    expect(withDaySeparators([], today)).toEqual([]);
  });
});

describe('Events page on a phone — the virtual list', () => {
  it('estimates two-line rows at 60px and day separators at 24, and measures the rows', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
    const page = await render(viewport(true), [
      ev('a', new Date(2026, 10, 5, 9, 0)),
      ev('c', new Date(2026, 10, 4, 23, 59)),
    ]);
    const items = page.listItems();
    expect(items.map(i => isDaySeparator(i) ? 'day' : i.id)).toEqual(['a', 'day', 'c']);

    const opts = page.virtualizer.options();
    expect(opts.count).toBe(3);
    expect(opts.estimateSize(0)).toBe(PHONE_ROW_ESTIMATE);
    expect(opts.estimateSize(1)).toBe(DAY_SEPARATOR_H);
    expect(opts.estimateSize(2)).toBe(PHONE_ROW_ESTIMATE);
    expect(opts.getItemKey(1)).toBe('day:2026-11-04');
    expect(page.measured()).toBe(true);
  });

  it('on a desktop a list of one day is the store\'s own rows, 17px each and unmeasured', async () => {
    const page = await render(viewport(false), [
      ev('a', new Date(2026, 10, 4, 9, 0)),
      ev('c', new Date(2026, 10, 4, 8, 59)),
    ]);
    expect(page.listItems()).toBe(page.store.displayedEvents());
    const opts = page.virtualizer.options();
    expect(opts.count).toBe(2);
    expect(ROW_H).toBe(17);
    expect(opts.estimateSize(0)).toBe(ROW_H);
    // The library fills a default measurer into its options; what the page decides is here.
    expect(page.measured()).toBe(false);
  });

  it('on a desktop a tail around midnight is parted by day though its two ends are of one', async () => {
    const page = await render(viewport(false), [
      ev('late', new Date(2026, 10, 3, 23, 59, 59)),
      ev('b', new Date(2026, 10, 4, 0, 0, 2)),
      ev('a', new Date(2026, 10, 4, 0, 0, 1)),
      ev('first', new Date(2026, 10, 3, 23, 59, 58)),
    ]);
    expect(page.listItems().map(i => isDaySeparator(i) ? `[${i.date}]` : i.id))
      .toEqual(['late', '[2026-11-04]', 'b', 'a', '[2026-11-03]', 'first']);
  });

  it('on a desktop a new day has a row of its own, as high as the others; the first day is the header\'s', async () => {
    const page = await render(viewport(false), [
      ev('a', new Date(2026, 10, 4, 9, 0)),
      ev('c', new Date(2026, 10, 3, 23, 59)),
    ]);
    expect(page.listItems().map(i => isDaySeparator(i) ? `[${i.date}]` : i.id)).toEqual(['a', '[2026-11-03]', 'c']);
    const opts = page.virtualizer.options();
    expect([0, 1, 2].map(i => opts.estimateSize(i))).toEqual([ROW_H, ROW_H, ROW_H]);
    expect(page.topDay()).toBe('2026-11-04');
    expect(page.stickyDay()).toBeNull();            // the phone's; the table has its header
  });

  it('has no day to name over an empty table', async () => {
    const page = await render(viewport(false), []);
    expect(page.topDay()).toBeNull();
  });

  it('a touch screen keeps 24px rows, day rows with them', async () => {
    const page = await render(viewport(false, true, true), [
      ev('a', new Date(2026, 10, 4, 9, 0)),
      ev('c', new Date(2026, 10, 3, 23, 59)),
    ]);
    expect(ROW_H_TOUCH).toBe(24);
    const opts = page.virtualizer.options();
    expect([0, 1, 2].map(i => opts.estimateSize(i))).toEqual([ROW_H_TOUCH, ROW_H_TOUCH, ROW_H_TOUCH]);
    expect(page.measured()).toBe(false);
  });

  it('"Older logs" goes to the last item, separators counted', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
    const page = await render(viewport(true), [
      ev('a', new Date(2026, 10, 5, 9, 0)),
      ev('c', new Date(2026, 10, 4, 23, 59)),
    ]);
    const scrollToIndex = vi.spyOn(page.virtualizer, 'scrollToIndex');
    page.scrollToOlderLogs();
    expect(scrollToIndex).toHaveBeenCalledWith(2, { behavior: 'auto' });
  });

  it('the tablet keeps the table: 120px service column, no measuring, the time alone', async () => {
    const page = await render(viewport(false, true), [ev('a', new Date(2026, 10, 5, 9, 0), 'a-very-long-service-name')]);
    expect(page.svcCol()).toBe('120px');
    expect(page.drawerWidth()).toBeNull();
    expect(page.measured()).toBe(false);
  });
});

describe('Events page on a phone — what belongs to the phone layout', () => {
  const rows = [ev('a', new Date(2026, 10, 5, 9, 0)), ev('c', new Date(2026, 10, 4, 23, 59))];

  it('marks the last-viewed row on the phone alone; a turn into the tablet drops the mark and the sheets', async () => {
    vi.spyOn(history, 'back').mockImplementation(() => {});
    const vp = viewport(true);
    const { fixture, page } = await mount(vp, rows);
    page.store.selectEvent('a');
    await fixture.whenStable();
    page.store.selectEvent(null);
    await fixture.whenStable();
    expect(page.lastViewedId()).toBe('a');
    expect(page.lastViewedMark()).toBe('a');

    page.store.openFilterSheet();
    page.openMessageSheet(rows[1]);
    vp.phone.set(false);
    vp.tablet.set(true);
    await fixture.whenStable();
    expect(page.lastViewedMark()).toBeNull();
    expect(page.store.filterSheetOpen()).toBe(false);
    expect(page.messageSheetEvent()).toBeNull();
  });
});

describe('Events page on a phone — the event layer in the history', () => {
  const rows = [ev('a', new Date(2026, 10, 5, 9, 0)), ev('c', new Date(2026, 10, 4, 23, 59))];
  const entry = (id: string) => ({ ameto: 'event-detail', id });

  it('reads the layer\'s mark off an entry\'s state', () => {
    expect(layerEventId(entry('a'))).toBe('a');
    expect(layerEventId({ ameto: 'event-detail' })).toBeNull();
    expect(layerEventId({ navigationId: 3 })).toBeNull();
    expect(layerEventId(null)).toBeNull();
  });

  it('pushes a marked entry when the layer opens and pops it when the layer closes any other way', async () => {
    const push = vi.spyOn(history, 'pushState');
    const back = vi.spyOn(history, 'back').mockImplementation(() => {});
    const { fixture, page } = await mount(viewport(true), rows);

    page.store.selectEvent('a');
    await fixture.whenStable();
    expect(push).toHaveBeenCalledTimes(1);
    expect(push).toHaveBeenCalledWith(entry('a'), '');
    expect(back).not.toHaveBeenCalled();

    page.store.selectEvent(null);
    await fixture.whenStable();
    expect(back).toHaveBeenCalledTimes(1);
    expect(push).toHaveBeenCalledTimes(1);
  });

  it('Back closes the layer without a second back; Forward onto the entry opens it again', async () => {
    const push = vi.spyOn(history, 'pushState');
    const back = vi.spyOn(history, 'back').mockImplementation(() => {});
    const { fixture, page } = await mount(viewport(true), rows);
    page.store.selectEvent('a');
    await fixture.whenStable();

    window.dispatchEvent(new PopStateEvent('popstate', { state: null }));
    expect(page.store.selectedId()).toBeNull();
    await fixture.whenStable();
    expect(back).not.toHaveBeenCalled();

    window.dispatchEvent(new PopStateEvent('popstate', { state: entry('c') }));
    expect(page.store.selectedId()).toBe('c');
    await fixture.whenStable();
    expect(push).toHaveBeenCalledTimes(1);

    // An entry whose event is no longer listed stays a plain one.
    window.dispatchEvent(new PopStateEvent('popstate', { state: null }));
    await fixture.whenStable();
    window.dispatchEvent(new PopStateEvent('popstate', { state: entry('gone') }));
    expect(page.store.selectedId()).toBeNull();
  });

  it('created on the layer\'s entry, brings the layer back with the first answer — or drops the entry', async () => {
    const back = vi.spyOn(history, 'back').mockImplementation(() => {});
    history.replaceState(entry('c'), '');
    const { fixture, page } = await mount(viewport(true), rows);
    await fixture.whenStable();
    expect(page.store.selectedId()).toBe('c');
    expect(back).not.toHaveBeenCalled();
    TestBed.resetTestingModule();

    history.replaceState(entry('gone'), '');
    const second = await mount(viewport(true), rows);
    await second.fixture.whenStable();
    expect(second.page.store.selectedId()).toBeNull();
    expect(back).toHaveBeenCalledTimes(1);
  });

  it('on a desktop no entry is pushed', async () => {
    const push = vi.spyOn(history, 'pushState');
    const { fixture, page } = await mount(viewport(false), rows);
    page.store.selectEvent('a');
    await fixture.whenStable();
    expect(push).not.toHaveBeenCalled();
  });

  it('rewrites the URL after the Router followed Back to an entry older than the state', async () => {
    const { fixture, page } = await mount(viewport(true), rows);
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    const events = router.events as Subject<RouterEvent>;

    // The Router's own navigation: nothing to put right.
    events.next(new NavigationStart(1, '/logs?filter=new', 'imperative'));
    events.next(new NavigationEnd(1, '/logs?filter=new', '/logs?filter=new'));
    expect(navigate).not.toHaveBeenCalled();

    // Back landed on the entry made before the last search: the address is the store's again.
    events.next(new NavigationStart(2, '/logs?filter=old', 'popstate'));
    events.next(new NavigationEnd(2, '/logs?filter=old', '/logs?filter=old'));
    expect(navigate).toHaveBeenCalledTimes(1);
    expect(navigate).toHaveBeenCalledWith([], expect.objectContaining({
      replaceUrl: true,
      queryParams: expect.objectContaining({ filter: page.store.filter() || null }),
    }));
    await fixture.whenStable();
  });
});
