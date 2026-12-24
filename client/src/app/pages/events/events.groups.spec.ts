import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, onTestFinished, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { ViewportService } from '../../core/services/viewport.service';
import { EventCountsFrameDto, EventDto, EventGroupDto, EventGroupsDto, EventQueryParams } from '../../core/models/event.model';
import { EventsStore } from './store/events.store';
import { EventsGroupsComponent } from './components/events-groups/events-groups';
import { EventsFilterBarComponent } from './components/events-filter-bar/events-filter-bar';
import { SignalsPanelComponent } from './signals-panel/signals-panel';
import { DropdownService } from '../../shared/services/overlay';

/**
 * The Groups view of the logs page (design canvas, page `logs-next`: "LogsNext-groups",
 * "LogsNext-groups-new", "LogsNext-groups-phone"): what the store asks the server and when, the
 * table that draws the answer, the open row, and the bell's block of new messages.
 *
 * <p>`Date` is faked; nothing else is (zoneless Angular schedules on setTimeout).</p>
 */

/** 13 Dec 2026 14:30:00 local. */
const NOW = new Date(2026, 11, 13, 14, 30);
const at = (h: number, m = 0, day = 13) => new Date(2026, 11, day, h, m).getTime();
const DAY_AGO = at(14, 30, 12);
/** A count as the page writes it: grouped by a thin space. */
const n = (text: string) => text.replace(/ (?=\d{3})/g, '\u202F');

interface GroupsQuery { filter?: string; from?: string; to?: string; limit?: number; newOnly?: boolean }
interface GroupsCall { q: GroupsQuery; out: Subject<EventGroupsDto> }
interface ListCall { q: EventQueryParams; out: Subject<EventDto> }

let groupCalls: GroupsCall[];
let lists: ListCall[];
let counts: { filter?: string }[];
let tails: number;

const api: Partial<ApiService> = {
  streamEvents: ((q: EventQueryParams) => {
    const out = new Subject<EventDto>();
    lists.push({ q, out });
    return out;
  }) as ApiService['streamEvents'],
  streamEventCounts: ((q: { filter?: string }) => {
    counts.push(q);
    return new Subject<EventCountsFrameDto>();
  }) as ApiService['streamEventCounts'],
  getEventGroups: ((q: GroupsQuery) => {
    const out = new Subject<EventGroupsDto>();
    groupCalls.push({ q, out });
    return out;
  }) as ApiService['getEventGroups'],
  streamLive: (() => { tails++; return NEVER; }) as ApiService['streamLive'],
  aggregate: () => NEVER,
  getServiceNames: () => of([]),
  recordSearch: () => of(undefined as void),
  getAlerts: () => of([]),
  getAlertState: () => of([]),
  getSearchHistory: () => of({ pinned: [], recent: [] }),
};

const group = (over: Partial<EventGroupDto> = {}): EventGroupDto => ({
  template: 'Payment {PaymentId} captured via {Provider}', count: 1407, level: 'Information',
  services: ['payments-api'], firstSeen: at(9, 41, 2), lastSeen: at(14, 27),
  trend: Array.from({ length: 24 }, (_, i) => i + 1), ...over,
});

const CAPTURE_FAILED = 'Capture failed for {PaymentId}: upstream timeout after {Elapsed} ms';

/** Three groups of 12 431 events, one of them new; 35 more groups hold the rest. */
function answer(over: Partial<EventGroupsDto> = {}): EventGroupsDto {
  return {
    from: new Date(DAY_AGO).toISOString(), to: NOW.toISOString(),
    total: 12431, groups: 38, allGroups: 38,
    rows: [
      group({ template: 'HTTP {Method} {Path} responded {StatusCode}', count: 3902, services: ['gateway', 'auth', 'orders'] }),
      group(),
      group({
        template: CAPTURE_FAILED, count: 214, level: 'Error', isNew: true,
        firstSeen: at(11, 14), lastSeen: at(13, 7), trend: [...Array.from({ length: 20 }, () => 0), 61, 146, 7, 0],
      }),
    ],
    moreGroups: 35, moreEvents: 6908,
    trackedSince: at(9, 40, 2), countedFrom: DAY_AGO, ...over,
  };
}

const row = (id: string, t: number, over: Partial<EventDto> = {}): EventDto =>
  ({ id, '@t': new Date(t).toISOString(), '@mt': CAPTURE_FAILED, '@l': 'Error', '@service': 'payments-api',
     props: { PaymentId: `pay_${id}`, Elapsed: 5000 }, ...over }) as EventDto;

function setUp(extra: unknown[] = []): InstanceType<typeof EventsStore> {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      provideRouter([]),
      { provide: ApiService, useValue: api },
      { provide: AuthService, useValue: { isAdmin: signal(true) } },
      { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      EventsStore,
      ...(extra as []),
    ],
  });
  return TestBed.inject(EventsStore);
}

const last = <T>(a: T[]) => a[a.length - 1];

beforeEach(() => {
  groupCalls = [];
  lists = [];
  counts = [];
  tails = 0;
  localStorage.clear();
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.useRealTimers();
});

describe('Events store — the Groups view', () => {
  it('asks for the groups of the applied filter over the list\u2019s window, in place of the list', () => {
    const store = setUp();
    store.applyFilter("@l = 'Error' and Elapsed > 5");
    expect(lists).toHaveLength(1);
    expect(groupCalls).toHaveLength(0);
    expect(store.groupsState()).toBe('idle');

    store.setView('groups');

    expect(store.view()).toBe('groups');
    expect(groupCalls).toHaveLength(1);
    // The whole filter, its level picks included: a group is of the events the list would show.
    expect(groupCalls[0].q).toEqual({
      filter: "@l = 'Error' and Elapsed > 5", from: new Date(DAY_AGO).toISOString(), to: undefined, newOnly: false,
    });
    expect(lists).toHaveLength(1);              // the rows are not read: there is no list
    expect(counts).toHaveLength(1);             // the chart counts the same question: not asked twice
    expect(store.events()).toEqual([]);
    expect(store.loading()).toBe(false);
    expect(store.groupsState()).toBe('loading');
    expect(store.groups()).toBeNull();

    const dto = answer();
    groupCalls[0].out.next(dto);
    expect(store.groupsState()).toBe('done');
    expect(store.groups()).toBe(dto);
  });

  it('sends no filter when there is none', () => {
    const store = setUp();
    store.setView('groups');
    expect(groupCalls[0].q.filter).toBeUndefined();
  });

  it('asks again whenever the question changes, and drops the rows of the last one at once', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.next(answer());

    store.applyFilter('Elapsed > 5');
    expect(groupCalls).toHaveLength(2);
    expect(groupCalls[0].out.observed).toBe(false);
    expect(groupCalls[1].q.filter).toBe('Elapsed > 5');
    expect(store.groups()).toBeNull();
    expect(store.groupsState()).toBe('loading');

    store.setTimePreset('7d');
    expect(groupCalls).toHaveLength(3);
    expect(groupCalls[2].q.from).toBe(new Date(at(14, 30, 6)).toISOString());
    expect(lists).toHaveLength(0);

    // The same view asked for again is not a question.
    store.setView('groups');
    expect(groupCalls).toHaveLength(3);
  });

  it('"New only" asks for the new templates alone, once per change', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.next(answer());

    store.setGroupsNewOnly(true);
    expect(groupCalls).toHaveLength(2);
    expect(groupCalls[1].q.newOnly).toBe(true);
    expect(store.groups()).toBeNull();
    store.setGroupsNewOnly(true);
    expect(groupCalls).toHaveLength(2);

    store.setGroupsNewOnly(false);
    expect(last(groupCalls).q.newOnly).toBe(false);
  });

  it('"New only" set while the list is shown is kept for the groups, and asks nothing', () => {
    const store = setUp();
    store.loadEvents();
    store.setGroupsNewOnly(true);
    expect(groupCalls).toHaveLength(0);

    store.setView('groups');
    expect(groupCalls[0].q.newOnly).toBe(true);
  });

  it('goes back to the list: the rows are read, and the groups are let go', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.next(answer());

    store.setView('events');
    expect(store.view()).toBe('events');
    expect(lists).toHaveLength(1);
    expect(store.groups()).toBeNull();
    expect(store.groupsState()).toBe('idle');

    // …and a request still out is cancelled with them.
    store.setView('groups');
    store.setView('events');
    expect(groupCalls[1].out.observed).toBe(false);
    expect(store.groupsState()).toBe('idle');
  });

  it('says why the groups were not counted, in the server\u2019s words, and asks again on Retry', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.error({ error: { error: ' Too many searches are running. ' } });

    expect(store.groupsState()).toBe('failed');
    expect(store.groupsError()).toBe('Too many searches are running.');
    expect(store.groups()).toBeNull();

    store.retryGroups();
    expect(groupCalls).toHaveLength(2);
    expect(store.groupsState()).toBe('loading');
    expect(store.groupsError()).toBe('');

    groupCalls[1].out.error(new Error('network'));
    expect(store.groupsError()).toBe('The groups could not be counted.');
  });

  it('an aggregation is a table of its own: no groups are asked for under it', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.next(answer());

    store.applyFilter('select count(*) from stream group by @l');
    expect(groupCalls).toHaveLength(1);
    expect(store.groups()).toBeNull();
    expect(store.groupsState()).toBe('idle');
  });

  it('a tail is of events: starting one leaves the groups, and the groups end one', () => {
    const store = setUp();
    store.setView('groups');
    groupCalls[0].out.next(answer());

    store.toggleLive();
    expect(store.view()).toBe('events');
    expect(store.live()).toBe(true);
    expect(tails).toBe(1);
    expect(store.groups()).toBeNull();

    store.setView('groups');
    expect(store.live()).toBe(false);
    expect(store.view()).toBe('groups');
    expect(groupCalls).toHaveLength(2);
  });

  it('"Show events" lists the narrowed filter', () => {
    const store = setUp();
    store.setView('groups');
    store.showEvents("@mt = 'x'");

    expect(store.view()).toBe('events');
    expect(store.filter()).toBe("@mt = 'x'");
    expect(store.filterInput()).toBe("@mt = 'x'");
    expect(last(lists).q.filter).toBe("@mt = 'x'");
    expect(groupCalls).toHaveLength(1);
    expect(store.groupsState()).toBe('idle');
  });

  it('the bell\u2019s "See all" is the Groups view of the last day, new messages only, of no filter', () => {
    const store = setUp();
    store.applyFilter('Elapsed > 5');
    store.setTimePreset('7d');
    store.toggleLive();

    store.showNewMessages();
    expect(store.live()).toBe(false);
    expect(store.view()).toBe('groups');
    expect(store.groupsNewOnly()).toBe(true);
    expect(store.filter()).toBe('');
    expect(store.filterInput()).toBe('');
    expect(store.timePreset()).toBe('1d');
    expect(last(groupCalls).q).toEqual({ filter: undefined, from: new Date(DAY_AGO).toISOString(), to: undefined, newOnly: true });
  });

  it('a click on a bar of the chart moves a list, and there is none', () => {
    const store = setUp();
    store.setView('groups');
    store.jumpTo(at(11, 45));
    expect(lists).toHaveLength(0);
    expect(store.view()).toBe('groups');
  });

  it('keeps the view in the link, and opens a link on it', () => {
    const store = setUp();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    store.setView('groups');
    groupCalls[0].out.next(answer());
    expect(last(navigate.mock.calls)[1]?.queryParams).toMatchObject({ view: 'groups', new: null });

    store.setGroupsNewOnly(true);
    groupCalls[1].out.next(answer());
    expect(last(navigate.mock.calls)[1]?.queryParams).toMatchObject({ view: 'groups', new: '1' });

    store.setView('events');
    last(lists).out.complete();
    expect(last(navigate.mock.calls)[1]?.queryParams).toMatchObject({ view: null, new: null });
  });

  it('opens a link that carries the view on the groups', () => {
    const store = setUp([{
      provide: ActivatedRoute,
      useValue: { snapshot: { queryParamMap: convertToParamMap({ view: 'groups', new: '1', filter: 'Elapsed > 5' }) } },
    }]);
    store.initFromUrl();

    expect(store.view()).toBe('groups');
    expect(store.groupsNewOnly()).toBe(true);
    expect(lists).toHaveLength(0);
    expect(groupCalls[0].q).toMatchObject({ filter: 'Elapsed > 5', newOnly: true });
  });

  it('a link without the view is the list, whatever else it says', () => {
    const store = setUp([{
      provide: ActivatedRoute,
      useValue: { snapshot: { queryParamMap: convertToParamMap({ new: '1', view: 'table' }) } },
    }]);
    store.initFromUrl();

    expect(store.view()).toBe('events');
    expect(store.groupsNewOnly()).toBe(false);
    expect(groupCalls).toHaveLength(0);
    expect(lists).toHaveLength(1);
  });
});

// ── The table ────────────────────────────────────────────────────────────────

interface Page {
  fixture: ComponentFixture<EventsGroupsComponent>;
  el: HTMLElement;
  store: InstanceType<typeof EventsStore>;
  settle: () => Promise<void>;
}

async function page(extra: unknown[] = [], dto: EventGroupsDto | null = answer()): Promise<Page> {
  const store = setUp(extra);
  store.setView('groups');
  if (dto) last(groupCalls).out.next(dto);
  const fixture = TestBed.createComponent(EventsGroupsComponent);
  const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
  await settle();
  return { fixture, el: fixture.nativeElement as HTMLElement, store, settle };
}

/** An element's text, its line breaks and indents as one space. Not `\s`: a count's thin space is of the text. */
const text = (el: Element | null | undefined) => (el?.textContent ?? '').replace(/[ \t\r\n]+/g, ' ').trim();

/**
 * A clipboard for one test. What the browser had is put back when the test ends: the specs of a
 * worker share one navigator, and a property left on it read-only is what the next spec would meet.
 */
function clipboardForThisTest() {
  const writeText = vi.fn().mockResolvedValue(undefined);
  const before = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
  Object.defineProperty(navigator, 'clipboard', { configurable: true, writable: true, value: { writeText } });
  onTestFinished(() => {
    if (before) Object.defineProperty(navigator, 'clipboard', before);
    else delete (navigator as { clipboard?: unknown }).clipboard;
  });
  return writeText;
}
const all = (el: Element, selector: string) => Array.from(el.querySelectorAll<HTMLElement>(selector));

describe('Groups table', () => {
  it('draws a row a template: count, share, trend, level, services, first and last seen, the template', async () => {
    const p = await page();

    expect(all(p.el, '.gh').map(text)).toEqual(
      ['', 'Count', 'Share', 'Trend', 'Level', 'Services', 'First seen', 'Last seen', 'Message template New only']);

    const rows = all(p.el, '.gr-row');
    expect(rows).toHaveLength(3);
    expect(rows.map(r => text(r.querySelector('.gr-n')))).toEqual([n('3 902'), n('1 407'), '214']);
    expect(rows.map(r => text(r.querySelector('.gr-pct')))).toEqual(['31.4 %', '11.3 %', '1.7 %']);
    expect(rows.map(r => r.querySelector<HTMLElement>('.gr-track i')!.style.width)).toEqual(['15.1px', '5.4px', '1px']);
    expect(rows.map(r => text(r.querySelector('.gr-badge')))).toEqual(['INF', 'INF', 'ERR']);
    expect(rows.map(r => r.dataset['level'])).toEqual(['information', 'information', 'error']);
    expect(rows.map(r => text(r.querySelector('.gr-svc-name')))).toEqual(['gateway', 'payments-api', 'payments-api']);
    expect(rows.map(r => text(r.querySelector('.gr-svc-more')))).toEqual(['+2', '', '']);
    expect(rows[0].querySelector<HTMLElement>('.gr-svc')!.title).toBe('gateway, auth, orders');
    expect(rows.map(r => all(r, '.gr-seen').map(text))).toEqual([
      ['2 Dec 09:41', '13 Dec 14:27'], ['2 Dec 09:41', '13 Dec 14:27'], ['13 Dec 11:14', '13 Dec 13:07'],
    ]);

    // Twenty-four bars a row; the new group's start where its events did.
    const bars = all(rows[2], '.gr-spark i').map(i => i.style.height);
    expect(bars).toHaveLength(24);
    expect(bars.slice(19)).toEqual(['0px', '7px', '16px', '1px', '0px']);

    // The template, its holes in their properties' colours; NEW on the one first seen in the range.
    expect(text(rows[2].querySelector('.gr-tpl-text'))).toBe(CAPTURE_FAILED);
    expect(all(rows[2], '.gr-tpl-text .msg-prop').map(text)).toEqual(['{PaymentId}', '{Elapsed}']);
    expect(rows.map(r => text(r.querySelector('.gr-new')))).toEqual(['', '', 'NEW']);

    expect(text(p.el.querySelector('.gr-more'))).toBe(n('35 more groups · 6 908 events'));
    expect(text(p.el.querySelector('.gr-footer'))).toBe(n('38 groups · 12 431 events · sorted by count'));
    expect(p.el.querySelector('.gr-info')).toBeNull();
    expect(p.el.querySelector('app-empty-state')).toBeNull();
  });

  it('says it is counting until the answer is in, and that nothing matched when nothing did', async () => {
    const p = await page([], null);
    expect(text(p.el.querySelector('.gr-footer'))).toBe('Counting…');
    expect(all(p.el, '.gr-row')).toHaveLength(0);
    expect(p.el.querySelector('app-empty-state')).toBeNull();

    last(groupCalls).out.next(answer({ total: 0, groups: 0, allGroups: 0, rows: [], moreGroups: 0, moreEvents: 0 }));
    await p.settle();
    expect(text(p.el.querySelector('app-empty-state'))).toBe('No events match the current filter');
    expect(text(p.el.querySelector('.gr-footer'))).toBe('0 groups · 0 events · sorted by count');
    expect(p.el.querySelector('.gr-more')).toBeNull();
  });

  it('"New only" asks for the new ones, and says under the header what new means', async () => {
    const p = await page();
    const chip = p.el.querySelector<HTMLButtonElement>('.gr-new-only')!;
    expect(chip.getAttribute('aria-pressed')).toBe('false');

    chip.click();
    expect(last(groupCalls).q.newOnly).toBe(true);
    const fresh = answer();
    last(groupCalls).out.next({ ...fresh, groups: 1, rows: [fresh.rows[2]], moreGroups: 0, moreEvents: 0 });
    await p.settle();

    expect(chip.getAttribute('aria-pressed')).toBe('true');
    expect(chip.classList.contains('on')).toBe(true);
    expect(text(p.el.querySelector('.gr-info'))).toBe(
      'New = first seen inside the selected range, checked against everything stored (templates are tracked since 2 Dec 2026)');
    expect(all(p.el, '.gr-row')).toHaveLength(1);
    expect(text(p.el.querySelector('.gr-footer'))).toBe('1 of 38 groups · 214 events · sorted by count');

    // None of them new: said as that, not as a filter that matched nothing.
    chip.click();
    chip.click();
    last(groupCalls).out.next({ ...fresh, groups: 0, rows: [], moreGroups: 0, moreEvents: 0 });
    await p.settle();
    expect(text(p.el.querySelector('app-empty-state'))).toBe('No new messages in this range');
  });

  it('says how far back an answer reaches when it is not the whole range, and why', async () => {
    const p = await page([], answer({ countedFrom: at(11, 30), partial: 'The count exceeded its 30s budget — narrow the time range or the filter.' }));
    expect(text(p.el.querySelector('.gr-info--partial'))).toBe(
      'Counted back to 13 Dec 11:30 · The count exceeded its 30s budget — narrow the time range or the filter.');

    // The whole range, with groups counted together: the reason alone.
    last(groupCalls).out.next(answer({ partial: 'More than 10,000 distinct messages — the rest are counted together.' }));
    p.store.retryGroups();
    last(groupCalls).out.next(answer({ partial: 'More than 10,000 distinct messages — the rest are counted together.' }));
    await p.settle();
    expect(text(p.el.querySelector('.gr-info--partial'))).toBe('More than 10,000 distinct messages — the rest are counted together.');
  });

  it('opens a row to its latest three events, read over the range the groups were counted over', async () => {
    const p = await page();
    p.store.applyFilter("@l = 'Error'");
    last(groupCalls).out.next(answer());
    await p.settle();
    const before = lists.length;

    const rowEl = () => all(p.el, '.gr-row')[2];
    rowEl().click();
    await p.settle();

    expect(lists).toHaveLength(before + 1);
    expect(last(lists).q).toEqual({
      filter: `(@l = 'Error') and @mt = '${CAPTURE_FAILED}'`,
      from: new Date(DAY_AGO).toISOString(), to: NOW.toISOString(), count: 3, dir: 'backward',
    });
    expect(rowEl().classList.contains('open')).toBe(true);
    expect(rowEl().getAttribute('aria-expanded')).toBe('true');
    expect(p.el.querySelector('.gr-open .go-spin')).not.toBeNull();
    expect(all(p.el, '.go-row')).toHaveLength(0);

    last(lists).out.next(row('7R1c', at(13, 7)));
    last(lists).out.next(row('7R0q', at(13, 2)));
    last(lists).out.next(row('7Qz8', at(12, 58), { '@service': undefined }));
    last(lists).out.complete();
    await p.settle();

    expect(text(p.el.querySelector('.go-cap'))).toBe('Latest 3 of 214');
    const events = all(p.el, '.go-row');
    expect(events.map(e => text(e.querySelector('.go-ts')))).toEqual(
      ['2026-12-13 13:07:00.000', '2026-12-13 13:02:00.000', '2026-12-13 12:58:00.000']);
    expect(events.map(e => text(e.querySelector('.go-svc')))).toEqual(['payments-api', 'payments-api', '']);
    expect(text(events[0].querySelector('.go-msg'))).toBe('Capture failed for pay_7R1c: upstream timeout after 5000 ms');
    expect(all(p.el, '.go-btn').map(text)).toEqual(['Show events', 'Exclude', 'Create alert…', 'Copy template']);
    expect(p.el.querySelector('.gr-open')!.getAttribute('data-level')).toBe('error');

    // A second click closes it; another row opens in its place; another answer closes whatever is open.
    rowEl().click();
    await p.settle();
    expect(p.el.querySelector('.gr-open')).toBeNull();

    all(p.el, '.gr-row')[0].click();
    all(p.el, '.gr-row')[1].click();
    await p.settle();
    expect(all(p.el, '.gr-row').map(r => r.classList.contains('open'))).toEqual([false, true, false]);
    expect(lists[lists.length - 2].out.observed).toBe(false);

    p.store.retryGroups();
    last(groupCalls).out.next(answer());
    await p.settle();
    expect(p.el.querySelector('.gr-open')).toBeNull();
    expect(last(lists).out.observed).toBe(false);
  });

  it('counts the events it could show: a group of two shows two', async () => {
    const p = await page();
    all(p.el, '.gr-row')[2].click();
    last(lists).out.next(row('a', at(13, 7)));
    last(lists).out.next(row('b', at(13, 2)));
    last(lists).out.complete();
    await p.settle();
    expect(text(p.el.querySelector('.go-cap'))).toBe('Latest 2 of 214');
  });

  it('keeps what arrived when the read of the latest events fails, and says so when nothing did', async () => {
    const p = await page();
    all(p.el, '.gr-row')[2].click();
    last(lists).out.next(row('a', at(13, 7)));
    last(lists).out.error(new Error('budget'));
    await p.settle();
    expect(text(p.el.querySelector('.go-cap'))).toBe('Latest 1 of 214');
    expect(all(p.el, '.go-row')).toHaveLength(1);

    all(p.el, '.gr-row')[1].click();
    last(lists).out.error(new Error('down'));
    await p.settle();
    expect(text(p.el.querySelector('.go-cap'))).toBe('Could not read the latest events');
    expect(all(p.el, '.go-btn')).toHaveLength(4);
  });

  it('"Show events" lists the group, "Exclude" counts the groups without it', async () => {
    const p = await page();
    p.store.applyFilter('Elapsed > 5');
    last(groupCalls).out.next(answer());
    await p.settle();

    const open = async () => { all(p.el, '.gr-row')[2].click(); await p.settle(); };
    const button = (label: string) => all(p.el, '.go-btn').find(b => text(b) === label)!;

    await open();
    button('Exclude').click();
    expect(p.store.view()).toBe('groups');
    expect(p.store.filter()).toBe(`(Elapsed > 5) and @mt <> '${CAPTURE_FAILED}'`);
    expect(last(groupCalls).q.filter).toBe(p.store.filter());

    last(groupCalls).out.next(answer());
    await p.settle();
    await open();
    button('Show events').click();
    expect(p.store.view()).toBe('events');
    expect(p.store.filter()).toBe(`((Elapsed > 5) and @mt <> '${CAPTURE_FAILED}') and @mt = '${CAPTURE_FAILED}'`);
    expect(last(lists).q.filter).toBe(p.store.filter());
  });

  it('"Create alert…" opens a new rule on the group\u2019s filter, for those who can save one', async () => {
    const p = await page();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    all(p.el, '.gr-row')[2].click();
    await p.settle();

    all(p.el, '.go-btn').find(b => text(b) === 'Create alert…')!.click();
    expect(navigate).toHaveBeenCalledWith(['/signals/rules/new'], { queryParams: { from: 'logs', q: `@mt = '${CAPTURE_FAILED}'` } });
  });

  it('shows no "Create alert…" to someone who cannot save a rule', async () => {
    const p = await page([{ provide: AuthService, useValue: { isAdmin: signal(false) } }]);
    all(p.el, '.gr-row')[2].click();
    await p.settle();
    expect(all(p.el, '.go-btn').map(text)).toEqual(['Show events', 'Exclude', 'Copy template']);
  });

  it('"Copy template" copies the template as it is written', async () => {
    const p = await page();
    const writeText = clipboardForThisTest();
    all(p.el, '.gr-row')[2].click();
    await p.settle();

    all(p.el, '.go-btn').find(b => text(b) === 'Copy template')!.click();
    expect(writeText).toHaveBeenCalledWith(CAPTURE_FAILED);
  });

  it('quotes a template so the filter reads back as it', async () => {
    const tricky = "User 'O''Brien' at C:\\temp {Path}";
    const p = await page([], answer({ rows: [group({ template: tricky })] }));
    all(p.el, '.gr-row')[0].click();
    expect(last(lists).q.filter).toBe("@mt = 'User ''O''''Brien'' at C:\\\\temp {Path}'");
  });

  it('does not open a row whose template the answer cut short: no filter could name it', async () => {
    const p = await page([], answer({ rows: [group({ template: 'x'.repeat(2048), templateCut: true })] }));
    const rowEl = all(p.el, '.gr-row')[0];
    expect(rowEl.classList.contains('fixed')).toBe(true);
    expect(rowEl.querySelector('.gr-chev')).toBeNull();
    expect(rowEl.getAttribute('aria-expanded')).toBeNull();

    rowEl.click();
    await p.settle();
    expect(p.el.querySelector('.gr-open')).toBeNull();
    expect(lists).toHaveLength(0);
  });

  it('writes a template as text, whatever it holds', async () => {
    const p = await page([], answer({ rows: [group({ template: '<img src=x onerror=alert(1)> {A}' })] }));
    expect(p.el.querySelector('.gr-tpl-text img')).toBeNull();
    expect(text(p.el.querySelector('.gr-tpl-text'))).toBe('<img src=x onerror=alert(1)> {A}');
  });
});

describe('Groups on a phone', () => {
  const PHONE = [{ provide: ViewportService, useValue: { phone: signal(true), tablet: signal(false), coarse: signal(true) } }];

  it('draws a card a template, and a tap shows the group\u2019s events', async () => {
    const p = await page(PHONE);

    expect(p.el.querySelector('.gr-head')).toBeNull();
    expect(p.el.querySelector('.gr-row')).toBeNull();
    const cards = all(p.el, '.gr-card');
    expect(cards).toHaveLength(3);
    expect(Array.from(cards[2].querySelector('.gc-l1')!.children).map(text)).toEqual(['214', 'NEW', 'ERR', '13 Dec 13:07']);
    expect(Array.from(cards[0].querySelector('.gc-l1')!.children).map(text)).toEqual([n('3 902'), 'INF', '13 Dec 14:27']);
    expect(text(cards[2].querySelector('.gc-tpl'))).toBe(CAPTURE_FAILED);
    expect(all(cards[2], '.gr-spark i')).toHaveLength(24);
    expect(cards[2].dataset['level']).toBe('error');
    expect(text(p.el.querySelector('.gr-footer'))).toBe(n('38 groups · 12 431 events · sorted by count'));
    expect(p.el.querySelector('.gr-new-only')).not.toBeNull();

    cards[2].click();
    expect(p.store.view()).toBe('events');
    expect(p.store.filter()).toBe(`@mt = '${CAPTURE_FAILED}'`);
    expect(p.el.querySelector('.gr-open')).toBeNull();
  });
});

describe('Events | Groups in the filter bar', () => {
  async function bar(): Promise<{ el: HTMLElement; store: InstanceType<typeof EventsStore>; settle: () => Promise<void> }> {
    const store = setUp([{ provide: DropdownService, useValue: {} }]);
    const fixture = TestBed.createComponent(EventsFilterBarComponent);
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    return { el: fixture.nativeElement as HTMLElement, store, settle };
  }

  it('is the first thing in the bar, and switches the view', async () => {
    const b = await bar();
    const inner = b.el.querySelector('.filter-bar-inner')!;
    expect(inner.firstElementChild!.tagName.toLowerCase()).toBe('app-events-view-switch');

    const buttons = all(b.el, 'app-events-view-switch button');
    expect(buttons.map(text)).toEqual(['Events', 'Groups']);
    expect(buttons.map(x => x.getAttribute('aria-pressed'))).toEqual(['true', 'false']);

    buttons[1].click();
    await b.settle();
    expect(b.store.view()).toBe('groups');
    expect(groupCalls).toHaveLength(1);
    expect(buttons.map(x => x.getAttribute('aria-pressed'))).toEqual(['false', 'true']);
    expect(buttons.map(x => x.classList.contains('on'))).toEqual([false, true]);

    buttons[0].click();
    expect(b.store.view()).toBe('events');
  });

  it('is not offered over an aggregation\u2019s table', async () => {
    const b = await bar();
    b.store.applyFilter('select count(*) from stream group by @l');
    await b.settle();
    expect(b.el.querySelector('app-events-view-switch')).toBeNull();
  });
});

describe('Signals panel — New messages · 24 h', () => {
  async function panel(): Promise<{ fixture: ComponentFixture<SignalsPanelComponent>; el: HTMLElement; settle: () => Promise<void> }> {
    setUp();
    const fixture = TestBed.createComponent(SignalsPanelComponent);
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    return { fixture, el: fixture.nativeElement as HTMLElement, settle };
  }

  it('asks for the templates first seen in the last day, whatever the page shows', async () => {
    await panel();
    expect(groupCalls).toHaveLength(1);
    expect(groupCalls[0].q).toEqual({
      from: new Date(DAY_AGO).toISOString(), to: NOW.toISOString(), newOnly: true, limit: 5,
    });
  });

  it('lists them between what is firing and the search history: level, template, first seen and events', async () => {
    const p = await panel();
    expect(p.el.querySelector('.sig-section-label--new')).toBeNull();

    const fresh = answer();
    groupCalls[0].out.next({
      ...fresh, groups: 7,
      rows: [group({ template: 'Retrying {Operation}', count: 502, level: 'Warning', isNew: true, firstSeen: at(11, 14) }), fresh.rows[2],
             group({ template: 'Circuit breaker opened', count: 1, level: 'Error', isNew: true, firstSeen: at(11, 31) })],
    });
    await p.settle();

    const label = p.el.querySelector('.sig-section-label--new')!;
    expect(Array.from(label.children).slice(1).map(text)).toEqual(['New messages · 24 h', '7', 'See all']);
    const items = all(p.el, '.sig-new');
    expect(items.map(i => text(i.querySelector('.sig-badge')))).toEqual(['WRN', 'ERR', 'ERR']);
    expect(items.map(i => text(i.querySelector('.sig-new-tpl')))).toEqual(['Retrying {Operation}', CAPTURE_FAILED, 'Circuit breaker opened']);
    expect(items.map(i => text(i.querySelector('.sig-new-l2')))).toEqual(
      ['first seen 11:14 · 502 events', 'first seen 11:14 · 214 events', 'first seen 11:31 · 1 event']);
    expect(items.map(i => i.dataset['level'])).toEqual(['warning', 'error', 'error']);

    // Before the search history, which is the panel's last block.
    const order = Array.from(p.el.querySelector('.sig-list')!.children).map(c => c.tagName.toLowerCase() === 'app-search-history' ? 'history' : c.className.split(' ')[0]);
    expect(order).toEqual(['sig-section-label', 'sig-new', 'sig-new', 'sig-new', 'history']);
  });

  it('a pick lists the message\u2019s events, and "See all" asks for the Groups view', async () => {
    const p = await panel();
    const picked: string[] = [];
    let seeAll = 0;
    p.fixture.componentInstance.messageSelected.subscribe(f => picked.push(f));
    p.fixture.componentInstance.newMessagesRequested.subscribe(() => seeAll++);
    const fresh = answer();
    groupCalls[0].out.next({ ...fresh, groups: 2, rows: [fresh.rows[2], group({ template: 'y'.repeat(2048), templateCut: true, isNew: true })] });
    await p.settle();

    const items = all(p.el, '.sig-new');
    items[0].click();
    expect(picked).toEqual([`@mt = '${CAPTURE_FAILED}'`]);

    // A template the answer cut short cannot be named in a filter.
    items[1].click();
    expect(picked).toHaveLength(1);
    expect(items[1].classList.contains('sig-new--fixed')).toBe(true);

    p.el.querySelector<HTMLButtonElement>('.sig-link')!.click();
    expect(seeAll).toBe(1);
  });

  it('shows no block when there is nothing new, or when the count failed', async () => {
    const p = await panel();
    groupCalls[0].out.next(answer({ groups: 0, rows: [] }));
    await p.settle();
    expect(p.el.querySelector('.sig-section-label--new')).toBeNull();
    expect(all(p.el, '.sig-new')).toHaveLength(0);

    TestBed.resetTestingModule();
    const q = await panel();
    last(groupCalls).out.error(new Error('down'));
    await q.settle();
    expect(q.el.querySelector('.sig-section-label--new')).toBeNull();
  });
});
