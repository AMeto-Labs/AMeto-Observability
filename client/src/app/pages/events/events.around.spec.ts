import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { ViewportService } from '../../core/services/viewport.service';
import { EventCountsFrameDto, EventDto, EventQueryParams } from '../../core/models/event.model';
import { FilterFieldComponent } from '../../shared/components/filter-field/filter-field';
import { EventsComponent } from './events';
import { EventsStore } from './store/events.store';
import { columnLayout } from './store/event-columns';
import { isoToDotNetUtcTicksString } from './store/events-filter.util';
import { EventsAroundBannerComponent } from './components/events-around-banner/events-around-banner';
import { EventsVolumeStripComponent } from './components/events-volume-strip/events-volume-strip';
import { EventListRowComponent } from './components/event-list-row/event-list-row';
import { EventDetailComponent } from './components/event-detail/event-detail';

/**
 * Surrounding events (design canvas, "LogsNext-around"): from one event, the list becomes the
 * events next to it in time — fifty after, itself, fifty before — of its service, with the
 * filter set aside and nothing of the question changed, and "Back to results" puts the page back.
 *
 * <p>What the server holds to for the two reads is in EventsAroundAnAnchorTests; here it is what
 * the page asks, what it makes of the answers, and what it puts back.</p>
 */

const DAY = 86_400_000;
/** 13 Dec 2026 14:30:00 local. */
const NOW = new Date(2026, 11, 13, 14, 30);
const T = (h: number, m: number, s = 0, ms = 0) => new Date(2026, 11, 13, h, m, s, ms).getTime();
const iso = (ms: number) => new Date(ms).toISOString();

const row = (id: string, at: number, service: string | null = 'payments-api', level = 'Information'): EventDto =>
  ({ id, '@t': iso(at), '@mt': `message ${id}`, '@l': level, ...(service ? { '@service': service } : {}) }) as EventDto;

/** The event looked around: an error of payments-api at 11:42:07.318. */
const AT = T(11, 42, 7, 318);
const ANCHOR = row('anchor', AT, 'payments-api', 'Error');
const CURSOR = { afterId: 'anchor', afterTs: isoToDotNetUtcTicksString(ANCHOR['@t']) };
const OF_SERVICE = "@service = 'payments-api'";
const FILTER = "PaymentId = 'pay_7Qk2'";

interface ListCall { q: EventQueryParams; out: Subject<EventDto> }
interface CountCall { filter?: string; from?: string; to?: string; bucket?: number; out: Subject<EventCountsFrameDto> }

let lists: ListCall[];
let counts: CountCall[];

const api: Partial<ApiService> = {
  streamEvents: ((q: EventQueryParams) => {
    const out = new Subject<EventDto>();
    lists.push({ q, out });
    return out;
  }) as ApiService['streamEvents'],
  streamEventCounts: ((q: { filter?: string; from?: string; to?: string; bucket?: number }) => {
    const out = new Subject<EventCountsFrameDto>();
    counts.push({ ...q, out });
    return out;
  }) as ApiService['streamEventCounts'],
  streamLive: () => NEVER,
  aggregate: () => NEVER,
  getServiceNames: () => of([]),
  recordSearch: () => of(undefined as void),
};

const last = <X>(a: X[]) => a[a.length - 1];
const send = (call: ListCall, ...rows: EventDto[]) => { for (const r of rows) call.out.next(r); call.out.complete(); };

function configure(extra: unknown[] = []): void {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      provideRouter([]),
      { provide: ApiService, useValue: api },
      { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      EventsStore,
      ...(extra as []),
    ],
  });
}

function setUp(extra: unknown[] = []): InstanceType<typeof EventsStore> {
  configure(extra);
  return TestBed.inject(EventsStore);
}

/** The page before the look-around: a filtered search whose three rows have come in. */
const RESULTS = [row('r1', T(14, 29)), ANCHOR, row('r3', T(9, 0))];
function searched(store: InstanceType<typeof EventsStore>, filter = FILTER): void {
  store.applyFilter(filter);
  send(lists[0], ...RESULTS);
}

/** Both sides of the look-around answered: two rows after the event, two before. */
const LATER = [row('l1', AT + 1000), row('l2', AT + 2000)];           // as the server sends them: nearest first
const EARLIER = [row('e1', AT - 1000), row('e2', AT - 5000)];
function landed(store: InstanceType<typeof EventsStore>, anchor = ANCHOR): { later: ListCall; earlier: ListCall } {
  store.lookAround(anchor);
  const [later, earlier] = lists.slice(-2);
  send(later, ...LATER);
  send(earlier, ...EARLIER);
  return { later, earlier };
}

/** The hour around the event in sixty one-minute bars: two events a minute, thirty in the event's own. */
function hourFrame(): EventCountsFrameDto {
  const from = T(11, 12);
  const info = Array.from({ length: 60 }, () => 2);
  const err = Array.from({ length: 60 }, (_, i) => i === 30 ? 28 : 0);
  return {
    bucketSeconds: 60,
    buckets: info.map((_, i) => from + i * 60_000),
    countedFrom: from,
    total: 148,
    levels: [{ level: 'Information', count: 120, points: info }, { level: 'Error', count: 28, points: err }],
  };
}

beforeEach(() => {
  lists = [];
  counts = [];
  localStorage.clear();
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.useRealTimers();
});

describe('Events store — looking around an event', () => {
  let store: InstanceType<typeof EventsStore>;
  beforeEach(() => { store = setUp(); });

  const ids = () => store.events().map(e => e.id);

  it('reads the events after and the events before, each from the event as a cursor, within a day of it', () => {
    searched(store);
    store.lookAround(ANCHOR);

    const [later, earlier] = lists.slice(1);
    expect(lists).toHaveLength(3);
    expect(later.q).toEqual({
      filter: OF_SERVICE, from: iso(AT - 1), to: iso(AT + DAY), count: 50, dir: 'forward', ...CURSOR,
    });
    expect(earlier.q).toEqual({
      filter: OF_SERVICE, from: iso(AT - DAY), to: iso(AT + 1), count: 50, dir: 'backward', ...CURSOR,
    });
    expect(store.around()).toMatchObject({ anchor: ANCHOR, scope: 'service' });
    expect(ids()).toEqual(['anchor']);
    expect(store.loading()).toBe(true);

    // One side alone is not the answer.
    send(later, ...LATER);
    expect(ids()).toEqual(['anchor']);
    expect(store.loading()).toBe(true);

    send(earlier, ...EARLIER);
    // Newest first, as the page lists: the later rows turned round, the event, the earlier rows.
    expect(ids()).toEqual(['l2', 'l1', 'anchor', 'e1', 'e2']);
    expect(store.loading()).toBe(false);
    expect(store.aroundSides()).toEqual({ after: 2, before: 2 });
    expect(store.aroundService()).toBe('payments-api');
    expect(store.around()).toMatchObject({ hasLater: false, hasEarlier: false });
    expect(store.centerOn()).toEqual({ id: 'anchor', seq: 1 });
    expect(store.selectedEvent()).toBe(ANCHOR);
    expect(store.hasMore()).toBe(false);
  });

  it('changes nothing of the question: the filter and the range are set aside, not replaced', () => {
    searched(store);
    landed(store);
    expect(store.filter()).toBe(FILTER);
    expect(store.filterInput()).toBe(FILTER);
    expect(store.timePreset()).toBe('1d');
  });

  it('puts the event in once, should a read send it', () => {
    searched(store);
    store.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    send(later, ANCHOR, LATER[0]);
    send(earlier, ANCHOR, EARLIER[0]);
    expect(ids()).toEqual(['l1', 'anchor', 'e1']);
  });

  it('quotes the service as the filter language reads it', () => {
    store.loadEvents();
    store.lookAround(row('q', AT, "O'Brien\\x"));
    expect(last(lists).q.filter).toBe("@service = 'O''Brien\\\\x'");
  });

  // ── The dots ──────────────────────────────────────────────────────────
  it('finds which rows the set-aside filter matches with one read of it over what the page spans', () => {
    searched(store);
    landed(store);

    const marks = last(lists);
    expect(lists).toHaveLength(4);
    expect(marks.q).toEqual({
      filter: `(${OF_SERVICE}) and (${FILTER})`,
      from: iso(AT - 5000 - 1), to: iso(AT + 2000 + 1),
      count: 5 + 50, dir: 'backward',
    });
    // The column is there at once; the dots come with the answer.
    expect(store.around()!.matches).toEqual(new Set());

    send(marks, ANCHOR, EARLIER[1], row('same-instant-off-the-page', AT + 2000));
    expect([...store.around()!.matches!]).toEqual(['anchor', 'e2']);
  });

  it('has no dots where there is no filter, and takes them away where the server could not say', () => {
    store.loadEvents();
    send(lists[0], ...RESULTS);
    landed(store);
    expect(lists).toHaveLength(3);                 // the list, and the two sides: nothing to match
    expect(store.around()!.matches).toBeNull();

    store.applyFilter(FILTER);
    landed(store);
    last(lists).out.error(new Error('The search exceeded its budget'));
    // Not a banner over rows that are right; and no dotless row reading as "does not match".
    expect(store.around()!.matches).toBeNull();
    expect(store.error()).toBeNull();
  });

  // ── This service | All services ───────────────────────────────────────
  it('reads every service\u2019s neighbours on "All services", and the count with them', () => {
    searched(store);
    const first = landed(store);
    const marks = last(lists);
    const before = lists.length;

    store.setAroundScope('all');
    expect(first.later.out.observed).toBe(false);
    expect(marks.out.observed).toBe(false);        // the dots of the other scope are not waited for
    expect(lists).toHaveLength(before + 2);
    expect(lists[before].q).toMatchObject({ dir: 'forward', ...CURSOR });
    expect(lists[before].q.filter).toBeUndefined();
    expect(lists[before + 1].q.filter).toBeUndefined();
    expect(store.aroundService()).toBeNull();
    expect(ids()).toEqual(['anchor']);
    expect(last(counts).filter).toBeUndefined();

    send(lists[before], row('other', AT + 10, 'gateway'));
    send(lists[before + 1]);
    expect(ids()).toEqual(['other', 'anchor']);
    expect(last(lists).q.filter).toBe(FILTER);     // the dots: the filter alone, there is no scope to add

    store.setAroundScope('all');                   // already there
    expect(lists).toHaveLength(before + 3);
  });

  it('has only "All services" for an event that names no service', () => {
    store.loadEvents();
    store.lookAround(row('bare', AT, null));
    expect(store.around()!.scope).toBe('all');
    expect(last(lists).q.filter).toBeUndefined();

    const before = lists.length;
    store.setAroundScope('service');
    expect(store.around()!.scope).toBe('all');
    expect(lists).toHaveLength(before);
  });

  // ── Load 50 later, Load 50 earlier ────────────────────────────────────
  it('pages each way from its edge row, by the two buttons and never by the scroll', () => {
    store.loadEvents();
    store.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    const fiftyLater = Array.from({ length: 50 }, (_, i) => row(`l${i}`, AT + (i + 1) * 1000));
    const fiftyEarlier = Array.from({ length: 50 }, (_, i) => row(`e${i}`, AT - (i + 1) * 1000));
    send(later, ...fiftyLater);
    send(earlier, ...fiftyEarlier);
    expect(store.around()).toMatchObject({ hasLater: true, hasEarlier: true });
    expect(store.events()).toHaveLength(101);
    expect(ids()[0]).toBe('l49');

    const before = lists.length;
    store.loadMore();                               // the scroll reaching the end of the list
    expect(lists).toHaveLength(before);

    store.loadAroundSide(true);
    expect(store.around()!.loadingLater).toBe(true);
    expect(last(lists).q).toEqual({
      filter: OF_SERVICE, from: iso(AT + 50_000 - 1), to: iso(AT + DAY), count: 50, dir: 'forward',
      afterId: 'l49', afterTs: isoToDotNetUtcTicksString(iso(AT + 50_000)),
    });
    store.loadAroundSide(true);                     // one page at a time
    expect(lists).toHaveLength(before + 1);

    send(last(lists), row('m1', AT + 51_000), row('l49', AT + 50_000), row('m2', AT + 52_000));
    expect(ids().slice(0, 3)).toEqual(['m2', 'm1', 'l49']);
    expect(store.events()).toHaveLength(103);
    expect(store.around()).toMatchObject({ loadingLater: false, hasLater: false });   // a short page: the end
    expect(store.prependAnchor()).toEqual({ id: 'l49', seq: 1 });                     // the page keeps the reader's row
    expect(store.aroundSides()).toEqual({ after: 52, before: 50 });

    store.loadAroundSide(false);
    expect(last(lists).q).toEqual({
      filter: OF_SERVICE, from: iso(AT - DAY), to: iso(AT - 50_000 + 1), count: 50, dir: 'backward',
      afterId: 'e49', afterTs: isoToDotNetUtcTicksString(iso(AT - 50_000)),
    });
    last(lists).out.next(row('older', AT - 60_000));
    last(lists).out.error(new Error('The connection was lost'));
    expect(last(ids())).toBe('older');              // what arrived is kept
    expect(store.error()).toBe('The connection was lost');
    expect(store.around()).toMatchObject({ loadingEarlier: false, hasEarlier: false });

    store.loadAroundSide(true);                     // nothing later is left to ask for
    expect(lists).toHaveLength(before + 2);
  });

  it('asks for the dots of the rows a page brought, and adds them to the ones it has', () => {
    searched(store);
    store.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    send(later, ...LATER);
    send(earlier, ...Array.from({ length: 50 }, (_, i) => row(`e${i}`, AT - (i + 1) * 1000)));
    send(last(lists), ANCHOR);
    expect([...store.around()!.matches!]).toEqual(['anchor']);

    store.loadAroundSide(false);
    const page = last(lists);
    send(page, row('x1', AT - 51_000), row('x2', AT - 53_000));

    const marks = last(lists);
    expect(marks).not.toBe(page);
    expect(marks.q).toMatchObject({
      filter: `(${OF_SERVICE}) and (${FILTER})`, from: iso(AT - 53_000 - 1), to: iso(AT - 51_000 + 1), count: 2 + 50,
    });
    send(marks, row('x2', AT - 53_000));
    expect([...store.around()!.matches!]).toEqual(['anchor', 'x2']);
  });

  // ── The chart and the chips ───────────────────────────────────────────
  it('counts the hour around the event\u2019s minute, a minute a bar, in its scope and without the filter', () => {
    searched(store);
    counts[0].out.next({ bucketSeconds: 900, buckets: [T(14, 15)], countedFrom: T(14, 15), total: 3, levels: [{ level: 'Error', count: 3, points: [3] }] });
    counts[0].out.complete();
    landed(store);

    expect(counts).toHaveLength(2);
    expect(counts[1]).toMatchObject({
      filter: OF_SERVICE, from: iso(T(11, 12)), to: iso(T(12, 12) - 1), bucket: 60,
    });
    expect(store.volumeState()).toBe('counting');

    counts[1].out.next(hourFrame());
    counts[1].out.complete();
    // The chips say what the hour holds — the list under them is that hour's.
    expect(store.levelCounts()).toEqual({ information: 120, error: 28 });
    expect(store.allLevelsCount()).toBe(148);
  });

  it('leaves the list alone when its chart is clicked or dragged: there is no range of its own to move in', () => {
    searched(store);
    landed(store);
    const before = lists.length;

    store.jumpTo(T(11, 50));
    store.zoomTo(T(11, 30), T(11, 50));
    store.resetZoom();
    store.loadNewer();
    expect(lists).toHaveLength(before);
    expect(store.timePreset()).toBe('1d');
    expect(store.around()).not.toBeNull();
  });

  // ── Back to results ───────────────────────────────────────────────────
  it('does not put back the ticks of an export that ended during the look', () => {
    searched(store);
    store.toggleSelection(RESULTS[0]);
    store.toggleSelection(RESULTS[1]);
    landed(store);
    store.untick([RESULTS[0].id]);
    store.leaveAround();
    expect([...store.ticked().keys()]).toEqual([RESULTS[1].id]);
  });

  it('puts the list, the selection and the count back as they were, and asks the server nothing', () => {
    searched(store);
    const answer = { bucketSeconds: 900, buckets: [T(14, 15)], countedFrom: T(14, 15), total: 3, levels: [{ level: 'Error', count: 3, points: [3] }] };
    counts[0].out.next(answer);
    counts[0].out.complete();
    store.selectEvent('r3');
    store.toggleSelection(RESULTS[0]);
    const rows = store.events(), ticked = store.ticked();

    landed(store);
    expect(store.ticked().size).toBe(0);            // the rows of the look are others
    counts[1].out.next(hourFrame());
    const listsBefore = lists.length, countsBefore = counts.length;
    vi.setSystemTime(NOW.getTime() + 10 * 60_000);  // however long the look took

    store.leaveAround();
    expect(store.around()).toBeNull();
    expect(store.events()).toBe(rows);
    expect(store.ticked()).toBe(ticked);
    expect(ticked.size).toBe(1);
    expect(store.selectedId()).toBe('r3');
    expect(store.hasMore()).toBe(false);            // three rows were a short page
    expect(store.volume()).toBe(answer);
    expect(store.volumeState()).toBe('done');
    expect(store.levelCounts()).toEqual({ error: 3 });
    expect(store.aroundReturn()).toBe(1);
    expect(counts[1].out.observed).toBe(false);
    expect(lists).toHaveLength(listsBefore);
    expect(counts).toHaveLength(countsBefore);

    store.leaveAround();                            // nothing to leave
    expect(store.aroundReturn()).toBe(1);
  });

  it('puts back a count that was refused as refused, and the message a list cut short carried', () => {
    store.applyFilter(FILTER);
    lists[0].out.next(RESULTS[0]);
    lists[0].out.error(new Error('The search exceeded its 30s budget.'));
    counts[0].out.error(new Error('Too many searches are running. Try again in a moment.'));
    const rows = store.events();
    expect(store.error()).toBe('The search exceeded its 30s budget.');

    landed(store);
    expect(store.error()).toBeNull();               // the look-around's reads went well
    const countsBefore = counts.length;
    vi.setSystemTime(NOW.getTime() + 10 * 60_000);

    store.leaveAround();
    expect(store.events()).toBe(rows);
    expect(store.error()).toBe('The search exceeded its 30s budget.');
    expect(store.volumeState()).toBe('failed');
    expect(store.volumeError()).toContain('Too many searches');
    expect(counts).toHaveLength(countsBefore);      // Retry is the reader's to press
  });

  it('asks again for a count that was still running when the look-around began', () => {
    searched(store);
    landed(store);
    expect(counts[0].out.observed).toBe(false);     // the range's count gave way to the hour's

    store.leaveAround();
    expect(counts).toHaveLength(3);
    expect(counts[2]).toMatchObject({ filter: FILTER, bucket: 900 });
    expect(store.volumeState()).toBe('counting');
  });

  it('reads the results again when their first page was still on its way, and opens the same event', () => {
    store.applyFilter(FILTER);
    // Ten rows of the page are painted, and the read is still out.
    const painted = Array.from({ length: 10 }, (_, i) => row(`p${i}`, T(14, 20 - i)));
    for (const r of painted) lists[0].out.next(r);
    store.selectEvent('p3');
    store.lookAround(painted[3]);
    expect(lists[0].out.observed).toBe(false);

    store.leaveAround();
    expect(store.around()).toBeNull();
    expect(last(lists).q).toMatchObject({ filter: FILTER, dir: 'backward' });
    expect(last(lists).q.afterId).toBeUndefined();
    expect(store.loading()).toBe(true);
    expect(store.events()).toEqual([]);
    // Open again, though the list has yet to bring the row back.
    expect(store.selectedId()).toBe('p3');
    expect(store.selectedEvent()).toBe(painted[3]);
  });

  it('does not narrow its rows by a draft of the filter', () => {
    searched(store);
    store.setFilterInput("@service = 'orders-api'");
    expect(store.displayedEvents()).toEqual([]);    // outside a look-around a draft is a preview

    landed(store);
    expect(store.displayedEvents().map(e => e.id)).toEqual(['l2', 'l1', 'anchor', 'e1', 'e2']);

    store.leaveAround();
    expect(store.filterInput()).toBe("@service = 'orders-api'");   // and the draft is still the reader's
    expect(store.displayedEvents()).toEqual([]);
  });

  it('goes back to where the first look began after moving to another event inside it', () => {
    searched(store);
    const rows = store.events();
    landed(store);

    const other = row('e2', AT - 5000);
    store.lookAround(other);
    expect(store.around()!.anchor).toBe(other);
    expect(last(lists).q).toMatchObject({ afterId: 'e2', dir: 'backward' });

    store.setAroundScope('all');
    store.lookAround(ANCHOR);
    expect(store.around()!.scope).toBe('all');      // "All services", once chosen, stays chosen

    store.leaveAround();
    expect(store.events()).toBe(rows);
  });

  it('ends without putting anything back when another question is asked', () => {
    searched(store);
    landed(store);

    store.applyFilter('Elapsed > 5');
    expect(store.around()).toBeNull();
    expect(last(lists).q).toMatchObject({ filter: 'Elapsed > 5', dir: 'backward' });
    expect(store.events()).toEqual([]);

    store.leaveAround();
    expect(store.aroundReturn()).toBe(0);
    expect(store.events()).toEqual([]);
  });

  it('ends a tail to look around, and a tail started from it starts clean', () => {
    store.loadEvents();
    send(lists[0], ...RESULTS);
    store.startLive();
    store.lookAround(ANCHOR);
    expect(store.live()).toBe(false);
    expect(store.around()).not.toBeNull();

    landed(store);
    store.startLive();
    expect(store.around()).toBeNull();
    expect(store.live()).toBe(true);
    // The same filter as the tail before — and still not a continuation of the look-around's rows.
    expect(store.events()).toEqual([]);
    // Nor is the end of its fifty the end of what is under the tail: older rows can be asked for.
    expect(store.hasMore()).toBe(true);
  });

  it('leaves nothing loading when a tail is started while both sides are still being read', () => {
    searched(store);
    store.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    expect(store.loading()).toBe(true);

    store.startLive();
    expect(store.around()).toBeNull();
    expect(later.out.observed).toBe(false);
    expect(earlier.out.observed).toBe(false);
    expect(store.loading()).toBe(false);
    expect(store.hasMore()).toBe(true);
  });

  it('leaves nothing loading when a tail is started over a list still on its way', () => {
    store.applyFilter(FILTER);
    expect(store.loading()).toBe(true);

    store.startLive();
    expect(lists[0].out.observed).toBe(false);
    expect(store.loading()).toBe(false);
  });

  it('says why a read failed, keeps what came, and reads both sides again on Retry', () => {
    searched(store);
    store.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    later.out.error(new Error('Too many searches are running. Try again in a moment.'));
    send(earlier, ...EARLIER);

    expect(store.error()).toBe('Too many searches are running. Try again in a moment.');
    expect(store.loading()).toBe(false);
    expect(ids()).toEqual(['anchor', 'e1', 'e2']);
    expect(store.around()).toMatchObject({ hasLater: false, hasEarlier: false });

    const before = lists.length;
    store.retry();
    expect(store.error()).toBeNull();
    expect(lists.slice(before, before + 2).map(c => c.q.dir)).toEqual(['forward', 'backward']);
    expect(store.around()).not.toBeNull();
  });

  it('is not offered to an aggregation', () => {
    store.applyFilter('select count(*) group by @l');
    store.lookAround(ANCHOR);
    expect(store.around()).toBeNull();
  });
});

describe('the look-around banner', () => {
  let store: InstanceType<typeof EventsStore>;
  let fixture: ComponentFixture<EventsAroundBannerComponent>;
  let el: HTMLElement;
  let backs: number;

  const text = (sel: string) => el.querySelector(sel)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); };
  function mount(extra: unknown[] = []): void {
    store = setUp(extra);
    fixture = TestBed.createComponent(EventsAroundBannerComponent);
    el = fixture.nativeElement;
    backs = 0;
    fixture.componentInstance.back.subscribe(() => backs++);
  }
  const PHONE = [{ provide: ViewportService, useValue: { phone: signal(true), tablet: signal(false), coarse: signal(true) } }];

  it('is not there outside a look-around', async () => {
    mount();
    searched(store);
    await settle();
    expect(el.textContent!.trim()).toBe('');
  });

  it('names the event and its service, offers the two scopes, and has the way back', async () => {
    mount();
    searched(store);
    landed(store);
    await settle();

    expect(text('.ab .ab-el')).toBe('Surrounding events of 13 Dec 11:42:07.318 · payments-api');
    expect(text('.ab-note')).toBe('The filter is off while you look around');
    const [mine, all] = Array.from(el.querySelectorAll<HTMLButtonElement>('.ab-seg button'));
    expect([mine.textContent!.trim(), mine.getAttribute('aria-pressed')]).toEqual(['This service', 'true']);
    expect([all.textContent!.trim(), all.getAttribute('aria-pressed')]).toEqual(['All services', 'false']);

    all.click();
    await settle();
    expect(store.around()!.scope).toBe('all');
    expect(all.getAttribute('aria-pressed')).toBe('true');
    expect(text('.ab .ab-el')).toBe('Surrounding events of 13 Dec 11:42:07.318 · payments-api');   // still whose event it is

    expect(text('.ab-back')).toBe('Back to resultsEsc');
    el.querySelector<HTMLButtonElement>('.ab-back')!.click();
    expect(backs).toBe(1);
    expect(store.around()).not.toBeNull();          // the way back is the page's to take
  });

  it('says nothing of a filter when none is applied, and has no "This service" for an event with none', async () => {
    mount();
    store.loadEvents();
    store.lookAround(row('bare', AT, null));
    await settle();
    expect(el.querySelector('.ab-note')).toBeNull();
    expect(text('.ab .ab-el')).toBe('Surrounding events of 13 Dec 11:42:07.318');
    expect(el.querySelector<HTMLButtonElement>('.ab-seg button')!.disabled).toBe(true);
  });

  it('is three lines under the header on a phone, the legend of the dots with them', async () => {
    mount(PHONE);
    searched(store);
    landed(store);
    await settle();

    expect(el.querySelector('.ab')).toBeNull();
    expect(text('.ab-ph-what')).toBe('Around 11:42:07 · payments-api');
    expect(el.querySelectorAll('.ab-ph .ab-seg button')).toHaveLength(2);
    expect(text('.ab-ph-note > span:first-child')).toBe('The filter is off while you look around');
    expect(text('.ab-legend')).toBe('matches your filter');

    last(lists).out.error(new Error('no'));         // the dots could not be found: no legend for them
    await settle();
    expect(text('.ab-ph-note')).toBe('The filter is off while you look around');

    el.querySelector<HTMLButtonElement>('.ab-back-link')!.click();
    expect(backs).toBe(1);
  });
});

describe('a row of a look-around', () => {
  let fixture: ComponentFixture<EventListRowComponent>;
  let el: HTMLElement;

  async function mount(inputs: Record<string, unknown>): Promise<void> {
    setUp();
    fixture = TestBed.createComponent(EventListRowComponent);
    el = fixture.nativeElement;
    fixture.componentRef.setInput('event', ANCHOR);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    fixture.detectChanges();
    await fixture.whenStable();
  }

  it('has no dot and no tag outside one', async () => {
    await mount({});
    expect(el.querySelector('.ev-dot, .ev-anchor-tag')).toBeNull();
    expect(el.classList.contains('ev-marked')).toBe(false);
  });

  it('carries a dot after the level badge when it matches the filter, and keeps the place when it does not', async () => {
    await mount({ mark: true });
    const level = el.querySelector('.ev-level')!;
    expect(Array.from(level.children).map(c => c.className)).toEqual(['ev-lvl-badge', 'ev-dot on']);
    expect(el.querySelectorAll('.ev-dot')).toHaveLength(1);
    expect(level.querySelector('.ev-dot')!.getAttribute('title')).toBe('Matches your filter');
    expect(el.classList.contains('ev-marked')).toBe(true);

    fixture.componentRef.setInput('mark', false);
    fixture.detectChanges();
    expect(level.querySelector('.ev-dot')!.className).toBe('ev-dot');
    expect(level.querySelector('.ev-dot')!.getAttribute('title')).toBeNull();
    expect(el.classList.contains('ev-marked')).toBe(true);
  });

  it('carries it before its columns where the level is hidden', async () => {
    await mount({ mark: true, columns: columnLayout(['time', 'message']) });
    const dot = el.querySelector('.ev-dot')!;
    expect([el.querySelectorAll('.ev-dot').length, dot.className, dot.getAttribute('title')]).toEqual([1, 'ev-dot alone on', 'Matches your filter']);
    expect(dot.nextElementSibling!.className).toBe('ev-meta');

    fixture.componentRef.setInput('mark', false);
    fixture.detectChanges();
    expect(el.querySelector('.ev-dot')!.className).toBe('ev-dot alone');
    fixture.componentRef.setInput('mark', null);
    fixture.detectChanges();
    expect(el.querySelector('.ev-dot')).toBeNull();
  });

  it('is tagged and lit as the selected row is when it is the event looked around', async () => {
    await mount({ anchor: true });
    expect(el.classList.contains('ev-anchor')).toBe(true);
    const main = el.querySelector('.ev-main')!;
    expect(main.lastElementChild!.className).toBe('ev-anchor-tag');     // at the end of the row, after the message
    expect(main.lastElementChild!.textContent).toBe('anchor');
  });

  it('has the tag at the end of its first line on a phone', async () => {
    await mount({ anchor: true, phone: true });
    expect(el.querySelector('.ev-meta')!.lastElementChild!.className).toBe('ev-anchor-tag');
    expect(el.querySelectorAll('.ev-anchor-tag')).toHaveLength(1);
  });
});

describe('the filter field, off', () => {
  it('shows the expression in one muted colour with an "off" badge, and neither edits nor submits it', async () => {
    setUp();
    const fixture = TestBed.createComponent(FilterFieldComponent);
    const el: HTMLElement = fixture.nativeElement;
    let submitted = 0;
    fixture.componentInstance.submitted.subscribe(() => submitted++);
    fixture.componentRef.setInput('value', FILTER);
    fixture.detectChanges();
    await fixture.whenStable();
    const area = el.querySelector('textarea')!;
    expect(el.querySelector('.filter-hl--off')).toBeNull();
    expect(area.readOnly).toBe(false);

    fixture.componentRef.setInput('off', true);
    fixture.detectChanges();
    await fixture.whenStable();
    const off = el.querySelector('.filter-hl--off')!;
    expect(off.textContent).toBe(`${FILTER}off`);
    expect(off.querySelector('.filter-off')!.textContent).toBe('off');
    expect(off.querySelector('.fh-str, .fh-ident')).toBeNull();          // no syntax colours
    expect(el.querySelectorAll('.filter-hl')).toHaveLength(1);
    expect(area.readOnly).toBe(true);
    expect(area.getAttribute('aria-label')).toBe('Filter expression, off');
    expect(area.value).toBe(FILTER);

    const enter = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
    area.dispatchEvent(enter);
    expect(submitted).toBe(0);
    expect(enter.defaultPrevented).toBe(true);

    fixture.componentRef.setInput('off', false);
    fixture.detectChanges();
    area.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    expect(submitted).toBe(1);
  });
});

describe('the chart strip in a look-around', () => {
  it('shows the hour with a mark at the event, and is not a way to move the list', async () => {
    localStorage.setItem('Ameto-events-chart-open', '1');
    const store = setUp();
    const fixture = TestBed.createComponent(EventsVolumeStripComponent);
    const el: HTMLElement = fixture.nativeElement;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); };
    searched(store);
    landed(store);
    last(counts).out.next(hourFrame());
    last(counts).out.complete();
    await settle();

    expect(el.querySelector('.vs-cap-text')!.textContent!.trim()).toBe('148 events of payments-api · 1 min per bar');
    expect(el.querySelectorAll('.vs-bar')).toHaveLength(60);
    // 11:42 is the thirty-first bar of sixty: the mark stands in its middle.
    expect(parseFloat(el.querySelector<HTMLElement>('.vs-mark')!.style.left)).toBeCloseTo((30.5 / 60) * 100, 6);
    expect(el.querySelector('.vs-tick--l')!.textContent).toBe('11:12');
    expect(el.querySelector('.vs-tick--r')!.textContent).toBe('12:12');

    const bars = el.querySelector<HTMLElement>('.vs-bars')!;
    bars.getBoundingClientRect = () => ({ left: 0, width: 600, top: 0, height: 44, right: 600, bottom: 44, x: 0, y: 0, toJSON: () => ({}) });
    const at = (type: string, bar: number) =>
      bars.dispatchEvent(new MouseEvent(type, { clientX: bar * 10 + 5, bubbles: true, cancelable: true }));
    const before = lists.length;
    at('pointerdown', 40); at('pointerup', 40);                // a click
    at('pointerdown', 10); at('pointermove', 20); at('pointerup', 20);   // a drag
    bars.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }));
    bars.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(lists).toHaveLength(before);
    expect(el.querySelector('.vs-pill, .vs-band')).toBeNull();
    expect(store.around()).not.toBeNull();

    // It still says what a bar holds — without the hint of what a click would do.
    at('pointermove', 30);
    await settle();
    const tip = el.querySelector('.vs-tip')!;
    expect(tip.querySelector('b')!.textContent).toBe('13 Dec 11:42 – 11:43');
    expect(tip.textContent).toContain('30 events');
    expect(tip.querySelector('.vs-tip-h')).toBeNull();

    store.setAroundScope('all');
    last(counts).out.next({ ...hourFrame(), total: 500 });
    last(counts).out.complete();
    await settle();
    expect(el.querySelector('.vs-cap-text')!.textContent!.trim()).toBe('148 events of all services · 1 min per bar');
  });

  it('is not drawn on a phone, open or not', async () => {
    const phone = signal(false);
    const store = setUp([{ provide: ViewportService, useValue: { phone, tablet: signal(false), coarse: signal(false) } }]);
    const fixture = TestBed.createComponent(EventsVolumeStripComponent);
    const el: HTMLElement = fixture.nativeElement;
    searched(store);
    landed(store);
    last(counts).out.next(hourFrame());
    last(counts).out.complete();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(el.querySelector('.vs')).toBeNull();
    store.toggleChart();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(el.querySelector('.vs-cap-text')!.textContent!.trim()).toBe('148 events of payments-api · 1 min per bar');

    phone.set(true);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(el.querySelector('.vsp, .vs')).toBeNull();
  });
});

describe('the Timestamp menu of the detail', () => {
  async function menu(surrounding: boolean): Promise<{ fixture: ComponentFixture<EventDetailComponent>; items: () => string[] }> {
    setUp();
    const fixture = TestBed.createComponent(EventDetailComponent);
    fixture.componentRef.setInput('event', ANCHOR);
    fixture.componentRef.setInput('touch', true);              // the menu as a sheet: in the page, not an overlay
    fixture.componentRef.setInput('surrounding', surrounding);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.menuType.set('timestamp');
    fixture.detectChanges();
    await fixture.whenStable();
    const items = () => Array.from(document.querySelectorAll('.ctx-menu button')).map(b => b.textContent!.trim());
    return { fixture, items };
  }

  it('has "Surrounding events" first, in a group of its own, and asks the page for it', async () => {
    const { fixture, items } = await menu(true);
    expect(items().slice(0, 3)).toEqual(['Surrounding events', '± 5 seconds', '± 30 seconds']);
    const first = document.querySelector<HTMLButtonElement>('.ctx-menu button')!;
    expect(first.className).toBe('accent');
    expect(first.nextElementSibling!.tagName).toBe('HR');

    let asked = 0;
    fixture.componentInstance.surroundingRequested.subscribe(() => asked++);
    first.click();
    expect(asked).toBe(1);
    expect(fixture.componentInstance.menuType()).toBeNull();
  });

  it('does not offer it where the host has no list to show them in', async () => {
    const { items } = await menu(false);
    expect(items()[0]).toBe('± 5 seconds');
    expect(items()).not.toContain('Surrounding events');
  });
});

describe('Events page — into a look-around and back', () => {
  let fixture: ComponentFixture<EventsComponent>;
  async function page(extra: unknown[] = []): Promise<EventsComponent> {
    configure(extra);                               // the page provides its own store
    TestBed.overrideComponent(EventsComponent, {
      set: { template: '<div #eventsScroll style="height: 300px; overflow: auto"></div>', imports: [] },
    });
    fixture = TestBed.createComponent(EventsComponent);
    await fixture.whenStable();
    return fixture.componentInstance;
  }
  const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); };

  it('centres the list on the event once both sides are in, and goes back to the head it was left at', async () => {
    const p = await page();
    send(last(lists), ...RESULTS);
    await settle();
    const toIndex = vi.spyOn(p.virtualizer, 'scrollToIndex').mockImplementation(() => undefined);
    const toOffset = vi.spyOn(p.virtualizer, 'scrollToOffset').mockImplementation(() => undefined);

    p.lookAround(ANCHOR);
    await settle();
    expect(toIndex).not.toHaveBeenCalled();         // one row, and its neighbours still on their way

    const [later, earlier] = lists.slice(-2);
    send(later, ...LATER);
    send(earlier, ...EARLIER);
    await settle();
    const at = p.listItems().findIndex(item => item.id === 'anchor');
    expect(at).toBeGreaterThan(0);
    expect(toIndex).toHaveBeenCalledTimes(1);
    expect(toIndex).toHaveBeenCalledWith(at, { align: 'center', behavior: 'auto' });

    p.backToResults();
    await settle();
    expect(toOffset).toHaveBeenCalledWith(0, { behavior: 'auto' });
    expect(toIndex).toHaveBeenCalledTimes(1);
  });

  it('goes back to the row that was at the top when the reader had scrolled down', async () => {
    const p = await page();
    send(last(lists), ...RESULTS);
    await settle();
    const inner = p as unknown as { atHead: { set(v: boolean): void }; topRowKey(): string | undefined };
    inner.atHead.set(false);
    vi.spyOn(inner, 'topRowKey').mockReturnValue('r3');
    const toIndex = vi.spyOn(p.virtualizer, 'scrollToIndex').mockImplementation(() => undefined);
    const toOffset = vi.spyOn(p.virtualizer, 'scrollToOffset').mockImplementation(() => undefined);

    p.lookAround(ANCHOR);
    const [later, earlier] = lists.slice(-2);
    send(later, ...LATER);
    send(earlier, ...EARLIER);
    await settle();
    toIndex.mockClear();

    p.backToResults();
    await settle();
    const at = p.listItems().findIndex(item => item.id === 'r3');
    expect(at).toBeGreaterThan(0);
    expect(toIndex).toHaveBeenCalledTimes(1);
    expect(toIndex).toHaveBeenCalledWith(at, { align: 'start', behavior: 'auto' });
    expect(toOffset).not.toHaveBeenCalled();
  });
  const escape = () => {
    const ev = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    document.dispatchEvent(ev);
    return ev;
  };

  it('leaves on Escape — after the drawer, which has the key while it is open', async () => {
    const p = await page();
    send(last(lists), ...RESULTS);
    p.store.selectEvent('anchor');
    p.lookAround(ANCHOR);
    expect(p.store.around()).not.toBeNull();
    expect(p.store.selectedId()).toBe('anchor');    // docked beside the list: it stays open

    expect(escape().defaultPrevented).toBe(false);  // the drawer's own Escape; not the page's to take
    expect(p.store.around()).not.toBeNull();

    p.store.selectEvent(null);
    expect(escape().defaultPrevented).toBe(true);
    expect(p.store.around()).toBeNull();
    expect(p.store.events().map(e => e.id)).toEqual(['r1', 'anchor', 'r3']);

    expect(escape().defaultPrevented).toBe(false);  // nothing left for it to do
  });

  it('closes the detail where it covers the list, so the rows asked for can be seen', async () => {
    const phone = { phone: signal(true), tablet: signal(false), coarse: signal(true) };
    const p = await page([{ provide: ViewportService, useValue: phone }]);
    send(last(lists), ...RESULTS);
    p.store.selectEvent('anchor');
    p.lookAround(ANCHOR);
    expect(p.store.around()!.anchor).toBe(ANCHOR);
    expect(p.store.selectedId()).toBeNull();

    p.backToResults();
    expect(p.store.around()).toBeNull();
    expect(p.store.selectedId()).toBe('anchor');    // the event the reader came from is open again
  });
});
