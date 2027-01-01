import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { ViewportService } from '../../core/services/viewport.service';
import { EventCountsFrameDto, EventDto, EventQueryParams } from '../../core/models/event.model';
import { EventsStore } from './store/events.store';
import { isoToDotNetUtcTicksString } from './store/events-filter.util';
import { EventsVolumeStripComponent } from './components/events-volume-strip/events-volume-strip';
import { EventsFilterBarComponent } from './components/events-filter-bar/events-filter-bar';
import { DropdownService } from '../../shared/services/overlay';

/**
 * The count of what the query matches, over time (design canvas, page `logs-next`): what the
 * store asks the server and when, what the chips and the footer make of the answer, how a zoom
 * and a jump change the page — and the strip that draws it.
 *
 * <p>`Date` is faked, and `setInterval` where a tail's chart is on its timer. Not the rest:
 * zoneless Angular schedules change detection on setTimeout (see events.live-batching.spec.ts).</p>
 */

const MIN = 60_000;
/** 13 Dec 2026 14:30:00 local. */
const NOW = new Date(2026, 11, 13, 14, 30);
const at = (h: number, m = 0, day = 13) => new Date(2026, 11, day, h, m).getTime();
/** Where the default window, the last day, starts. */
const DAY_AGO = at(14, 30, 12);

interface CountCall { filter?: string; from?: string; to?: string; bucket?: number; out: Subject<EventCountsFrameDto> }
interface ListCall { q: EventQueryParams; out: Subject<EventDto> }

let counts: CountCall[];
let lists: ListCall[];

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

/** The day before NOW in 96 bars of fifteen minutes; the 85th is the incident, 11:30 – 11:45. */
const BUCKETS = Array.from({ length: 96 }, (_, i) => DAY_AGO + i * 15 * MIN);
const INCIDENT = 84;

function dayFrame(over: Partial<EventCountsFrameDto> = {}): EventCountsFrameDto {
  const info = BUCKETS.map((_, i) => i === INCIDENT ? 129 : 100);
  const warn = BUCKETS.map((_, i) => i === INCIDENT ? 187 : 0);
  const err = BUCKETS.map((_, i) => i === INCIDENT ? 96 : 0);
  const sum = (a: number[]) => a.reduce((x, y) => x + y, 0);
  return {
    bucketSeconds: 900,
    buckets: BUCKETS,
    countedFrom: BUCKETS[0],
    total: sum(info) + sum(warn) + sum(err),
    levels: [
      { level: 'Error', count: sum(err), points: err },
      { level: 'Information', count: sum(info), points: info },
      { level: 'Warning', count: sum(warn), points: warn },
    ],
    ...over,
  };
}
/** Every level's events in {@link dayFrame}: 95 × 100 + 129 + 187 + 96. */
const DAY_TOTAL = 9912;

const row = (id: string, t: number, level = 'Information'): EventDto =>
  ({ id, '@t': new Date(t).toISOString(), '@mt': 'm', '@l': level }) as EventDto;

function setUp(extra: unknown[] = []): InstanceType<typeof EventsStore> {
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
  return TestBed.inject(EventsStore);
}

beforeEach(() => {
  counts = [];
  lists = [];
  localStorage.clear();
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.useRealTimers();
});

describe('Events store — the count behind the chart', () => {
  let store: InstanceType<typeof EventsStore>;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
    store = setUp();
  });

  const last = <T>(a: T[]) => a[a.length - 1];

  it('asks for what the applied filter matches over the list\u2019s window, without its level picks', () => {
    store.applyFilter("@l in ['Error', 'Warning'] and Elapsed > 5");

    expect(counts).toHaveLength(1);
    expect(counts[0]).toMatchObject({
      filter: 'Elapsed > 5',
      from: new Date(DAY_AGO).toISOString(),
      to: NOW.toISOString(),          // the list's window is open-ended; a chart has two ends
      bucket: 900,
    });
    expect(lists[0].q.from).toBe(counts[0].from);
    expect(store.volumeLevels()).toEqual(['Warning', 'Error']);
    expect(store.volumeState()).toBe('counting');
    expect(store.volume()).toBeNull();
  });

  it('sends no filter when the level picks were all of it, and the whole of one it cannot split', () => {
    store.applyFilter("@l = 'Error'");
    expect(counts[0].filter).toBeUndefined();
    expect(store.volumeLevels()).toEqual(['Error']);

    store.applyFilter("@l = 'Error' or Elapsed > 5");
    expect(last(counts).filter).toBe("@l = 'Error' or Elapsed > 5");
    expect(store.volumeLevels()).toBeNull();
  });

  it('gives every chip its number over the range, and "of N" the picked levels\u2019 share', () => {
    store.applyFilter("@l in ['Error', 'Warning'] and Elapsed > 5");
    lists[0].out.next(row('a', at(14, 29), 'Error'));
    lists[0].out.complete();

    // Until the count says anything, the chips count the rows on the page, as they always did.
    expect(store.levelCounts()).toEqual({ error: 1 });
    expect(store.totalCount()).toBe(1);
    expect(store.allLevelsCount()).toBe(1);
    expect(store.countIsFloor()).toBe(false);

    counts[0].out.next(dayFrame());
    expect(store.levelCounts()).toEqual({ information: 9629, warning: 187, error: 96 });
    expect(store.allLevelsCount()).toBe(DAY_TOTAL);
    expect(store.totalCount()).toBe(187 + 96);
    expect(store.loadedCount()).toBe(1);
    expect(store.countIsFloor()).toBe(true);      // still counting: the numbers can only grow

    counts[0].out.complete();
    expect(store.volumeState()).toBe('done');
    expect(store.countIsFloor()).toBe(false);
  });

  it('never says the range holds fewer events than the page shows', () => {
    store.applyFilter('Elapsed > 5');
    for (let i = 0; i < 3; i++) lists[0].out.next(row(`r${i}`, at(14, 29)));
    lists[0].out.complete();
    counts[0].out.next(dayFrame({ total: 1, levels: [{ level: 'Information', count: 1, points: BUCKETS.map(() => 0) }] }));
    expect(store.totalCount()).toBe(3);
    expect(store.allLevelsCount()).toBe(3);
  });

  it('does not ask again for a level chip: the same count answers it', () => {
    store.applyFilter("@l in ['Error', 'Warning'] and Elapsed > 5");

    // While the count is still running it goes on, and the chip changes what is drawn of it.
    store.toggleLevel('Error');
    expect(store.filter()).toBe("@l = 'Warning' and Elapsed > 5");
    expect(counts).toHaveLength(1);
    expect(counts[0].out.observed).toBe(true);
    expect(store.volumeLevels()).toEqual(['Warning']);
    expect(lists).toHaveLength(2);                // the list is another question, and was asked

    counts[0].out.next(dayFrame());
    counts[0].out.complete();
    expect(store.totalCount()).toBe(187);

    // And once it has come in, it stands.
    store.toggleLevel('Error');
    store.setLevels(new Set(['Information']));
    expect(counts).toHaveLength(1);
    expect(store.volumeLevels()).toEqual(['Information']);
    expect(store.totalCount()).toBe(9629);
    expect(store.volumeState()).toBe('done');
  });

  it('asks an older answer\u2019s question again quietly: the answer stays up until the new one is whole', () => {
    store.applyFilter('Elapsed > 5');
    const first = dayFrame();
    counts[0].out.next(first);
    counts[0].out.complete();

    vi.setSystemTime(new Date(NOW.getTime() + 20_000));
    store.search();
    expect(counts).toHaveLength(2);
    expect(store.volume()).toBe(first);
    expect(store.volumeState()).toBe('done');

    // The new count's first slices are the same bars arriving again: not shown.
    counts[1].out.next(dayFrame({ countedFrom: BUCKETS[90], total: 600 }));
    expect(store.volume()).toBe(first);

    const second = dayFrame({ total: DAY_TOTAL + 5 });
    counts[1].out.next(second);
    counts[1].out.complete();
    expect(store.volume()).toBe(second);
    expect(store.volumeState()).toBe('done');

    // A refused re-ask leaves the answer that is up.
    vi.setSystemTime(new Date(NOW.getTime() + 60_000));
    store.search();
    counts[2].out.error(new Error('Too many searches are running. Try again in a moment.'));
    expect(store.volume()).toBe(second);
    expect(store.volumeState()).toBe('done');
    expect(store.volumeError()).toBe('');
  });

  it('drops the bars of another question at once', () => {
    store.applyFilter('Elapsed > 5');
    counts[0].out.next(dayFrame());

    store.applyFilter('Elapsed > 6');
    expect(counts).toHaveLength(2);
    expect(counts[0].out.observed).toBe(false);   // the old count is cancelled, not left running
    expect(store.volume()).toBeNull();
    expect(store.volumeState()).toBe('counting');

    // Another window is another question too.
    store.setTimePreset('3d');
    expect(counts).toHaveLength(3);
    expect(counts[2].bucket).toBe(3600);
  });

  it('says why a count failed, keeps the list, and asks again on Retry or the next load', () => {
    store.applyFilter('Elapsed > 5');
    lists[0].out.next(row('a', at(14, 29)));
    lists[0].out.complete();
    counts[0].out.next(dayFrame({ countedFrom: BUCKETS[90] }));
    counts[0].out.error(new Error('The connection was lost'));

    expect(store.volumeState()).toBe('failed');
    expect(store.volumeError()).toBe('The connection was lost');
    expect(store.volume()).toBeNull();            // half a count that ended in an error is not shown as one
    expect(store.events()).toHaveLength(1);
    expect(store.error()).toBeNull();
    expect(store.totalCount()).toBe(1);

    store.retryVolume();
    expect(counts).toHaveLength(2);
    expect(store.volumeState()).toBe('counting');

    counts[1].out.error(new Error('again'));
    store.search();                               // no answer is up: the next load asks, at once
    expect(counts).toHaveLength(3);
  });

  it('keeps what a count its budget stopped had, as a floor', () => {
    store.applyFilter('Elapsed > 5');
    const reason = 'The count exceeded its 60s budget — narrow the time range or the filter.';
    counts[0].out.next(dayFrame({ countedFrom: BUCKETS[27], partial: reason }));
    counts[0].out.complete();

    expect(store.volumeState()).toBe('partial');
    expect(store.volumeError()).toBe(reason);
    expect(store.countIsFloor()).toBe(true);
    expect(store.allLevelsCount()).toBe(DAY_TOTAL);
  });

  it('has no count for an aggregation, and one again for a list', () => {
    store.applyFilter('Elapsed > 5');
    counts[0].out.next(dayFrame());

    store.applyFilter('select count(*) group by @l');
    expect(counts).toHaveLength(1);
    expect(counts[0].out.observed).toBe(false);
    expect(store.volumeState()).toBe('idle');
    expect(store.volume()).toBeNull();

    store.applyFilter('Elapsed > 5');
    expect(counts).toHaveLength(2);
  });

  // ── Zoom ──────────────────────────────────────────────────────────────
  it('makes a zoom the range, and puts back the range before any zoom', () => {
    store.loadEvents();
    store.zoomTo(at(11, 15), at(13, 15));

    expect(store.timePreset()).toBe('custom');
    expect(store.customFrom()).toBe('2026-12-13 11:15');
    expect(store.customTo()).toBe('2026-12-13 13:14');
    expect(store.zoomReturn()).toEqual({ preset: '1d', from: '2026-12-12 14:30', to: '' });
    expect(last(lists).q.from).toBe(new Date(at(11, 15)).toISOString());
    expect(last(counts).bucket).toBe(60);         // two hours in minutes

    // A zoom inside a zoom still goes back to where the reader started.
    store.zoomTo(at(12, 0), at(12, 10));
    expect(store.customFrom()).toBe('2026-12-13 12:00');
    expect(store.zoomReturn()?.preset).toBe('1d');

    store.resetZoom();
    expect(store.timePreset()).toBe('1d');
    expect(store.zoomReturn()).toBeNull();
    expect(last(lists).q.from).toBe(new Date(DAY_AGO).toISOString());
    expect(last(counts).bucket).toBe(900);
  });

  it('zooms inside what was asked: a bar that reaches past the window stops at the window\u2019s end', () => {
    // Quarter-hour bars lie on the server's grid: the first is 09:30 – 09:45, the last 13:15 – 13:30.
    store.applyRange('2026-12-13 09:37', '2026-12-13 13:20');
    store.zoomTo(at(9, 30), at(13, 30));
    expect(store.customFrom()).toBe('2026-12-13 09:37');
    expect(store.customTo()).toBe('2026-12-13 13:20');

    // A selection inside the window is taken as it is.
    store.zoomTo(at(10, 0), at(10, 30));
    expect(store.customFrom()).toBe('2026-12-13 10:00');
    expect(store.customTo()).toBe('2026-12-13 10:29');

    // An open range ends now: its last bar's own end is still to come.
    store.setTimePreset('1d');
    vi.setSystemTime(NOW.getTime() + 25_000);
    store.zoomTo(at(14, 15), at(14, 45));
    expect(store.customFrom()).toBe('2026-12-13 14:15');
    expect(store.customTo()).toBe('2026-12-13 14:30');
  });

  it('forgets the zoom when the range is changed any other way', () => {
    store.loadEvents();
    store.zoomTo(at(11, 15), at(13, 15));
    store.setTimePreset('3d');
    expect(store.zoomReturn()).toBeNull();

    store.zoomTo(at(11, 15), at(13, 15));
    store.applyRange('2026-12-10 09:00', '2026-12-10 10:00');
    expect(store.zoomReturn()).toBeNull();

    const before = lists.length;
    store.resetZoom();                            // nothing to go back to: nothing is loaded
    expect(lists).toHaveLength(before);
  });

  // ── A click on a bar ──────────────────────────────────────────────────
  it('moves the list to a bar and leaves the range and the count as they were', () => {
    store.applyFilter('Elapsed > 5');
    counts[0].out.next(dayFrame());
    counts[0].out.complete();

    store.jumpTo(at(11, 45));
    expect(last(lists).q).toMatchObject({
      from: new Date(DAY_AGO).toISOString(),
      to: new Date(at(11, 45) - 1).toISOString(),   // the bar's last instant: the bound is inclusive
      dir: 'backward',
      filter: 'Elapsed > 5',
    });
    expect(store.hasNewer()).toBe(true);
    expect(store.timePreset()).toBe('1d');
    expect(counts).toHaveLength(1);
    expect(store.volumeState()).toBe('done');

    // The window's own last bar is the head of the list.
    store.jumpTo(at(14, 45));
    expect(last(lists).q.to).toBeUndefined();
    expect(store.hasNewer()).toBe(false);
  });

  it('reads back up from a moved list, a page at a time', () => {
    store.loadEvents();
    store.jumpTo(at(11, 45));
    const moved = last(lists);
    moved.out.next(row('a', at(11, 44)));
    moved.out.next(row('b', at(11, 40)));
    moved.out.complete();
    expect(store.events().map(e => e.id)).toEqual(['a', 'b']);

    store.loadNewer();
    expect(store.loadingNewer()).toBe(true);
    const newer = last(lists);
    expect(newer.q).toMatchObject({
      dir: 'forward', count: 50, afterId: 'a',
      afterTs: isoToDotNetUtcTicksString(new Date(at(11, 44)).toISOString()),
      from: new Date(DAY_AGO).toISOString(),
    });
    expect(newer.q.to).toBeUndefined();

    // Forward, the server sends the nearest first; on the page the newest is on top.
    newer.out.next(row('n1', at(11, 46)));
    newer.out.next(row('a', at(11, 44)));           // a row the page already has is not a second one
    newer.out.next(row('n2', at(11, 50)));
    newer.out.complete();

    expect(store.events().map(e => e.id)).toEqual(['n2', 'n1', 'a', 'b']);
    expect(store.prependAnchor()).toEqual({ id: 'a', seq: 1 });
    expect(store.loadingNewer()).toBe(false);
    expect(store.hasNewer()).toBe(false);           // a short page: that was the end of the window

    const before = lists.length;
    store.loadNewer();
    expect(lists).toHaveLength(before);
  });

  it('keeps offering newer rows after a full page, and stops after one that failed', () => {
    store.loadEvents();
    store.jumpTo(at(11, 45));
    last(lists).out.next(row('a', at(11, 44)));
    last(lists).out.complete();

    store.loadNewer();
    for (let i = 0; i < 50; i++) last(lists).out.next(row(`n${i}`, at(11, 45) + i * 1000));
    last(lists).out.complete();
    expect(store.events()).toHaveLength(51);
    expect(store.events()[0].id).toBe('n49');
    expect(store.hasNewer()).toBe(true);

    store.loadNewer();
    last(lists).out.next(row('m', at(12, 30)));
    last(lists).out.error(new Error('The connection was lost'));
    expect(store.error()).toBe('The connection was lost');
    expect(store.events()).toHaveLength(52);        // what arrived is kept
    expect(store.hasNewer()).toBe(false);
    expect(store.loadingNewer()).toBe(false);
  });
});

describe('Events store — a tail\u2019s chart', () => {
  let store: InstanceType<typeof EventsStore>;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    vi.setSystemTime(NOW);
    store = setUp();
  });

  it('is counted only while the chart is open: the last fifteen minutes, again every ten seconds', () => {
    store.applyFilter("@l = 'Error' and Elapsed > 5");
    counts[0].out.next(dayFrame());
    counts[0].out.complete();

    store.startLive();
    expect(counts).toHaveLength(1);
    expect(store.volumeState()).toBe('idle');       // closed: a tail asks for no chart
    expect(store.volume()).toBeNull();

    store.toggleChart();
    expect(counts).toHaveLength(2);
    expect(counts[1]).toMatchObject({
      filter: 'Elapsed > 5',
      from: new Date(NOW.getTime() - 15 * MIN).toISOString(),
      to: NOW.toISOString(),
      bucket: 10,
    });
    expect(store.volumeLive()).toBe(true);

    // The chips go on counting the rows the tail delivered, not the fifteen minutes.
    const live = dayFrame({ bucketSeconds: 10 });
    counts[1].out.next(live);
    expect(store.levelCounts()).toEqual({});
    expect(store.allLevelsCount()).toBe(0);

    // A count still out is not asked again over itself.
    vi.advanceTimersByTime(10_000);
    expect(counts).toHaveLength(2);
    counts[1].out.complete();

    vi.advanceTimersByTime(10_000);
    expect(counts).toHaveLength(3);
    expect(counts[2].from).toBe(new Date(NOW.getTime() + 20_000 - 15 * MIN).toISOString());
    expect(store.volume()).toBe(live);              // quietly: the bars stay until the next are whole

    store.toggleChart();
    expect(store.volumeState()).toBe('idle');
    expect(counts[2].out.observed).toBe(false);
    vi.advanceTimersByTime(60_000);
    expect(counts).toHaveLength(3);
  });

  it('moves the list to a bar of the tail\u2019s chart, and lets the tail run on when the range does not reach the bar', () => {
    store.loadEvents();
    store.startLive();
    store.toggleChart();
    store.jumpTo(NOW.getTime() - 5 * MIN);
    expect(store.live()).toBe(false);
    expect(lists[lists.length - 1].q.to).toBe(new Date(NOW.getTime() - 5 * MIN - 1).toISOString());

    // A range that closed three days ago: the tail's last fifteen minutes are not in it.
    store.applyRange('2026-12-10 09:00', '2026-12-10 10:00');
    store.startLive();
    const before = lists.length;
    store.jumpTo(NOW.getTime() - 5 * MIN);
    expect(store.live()).toBe(true);
    expect(lists).toHaveLength(before);

    // Nor in one that begins after the bar.
    store.toggleLive();
    store.applyRange('2026-12-13 14:28', '');
    store.startLive();
    const again = lists.length;
    store.jumpTo(NOW.getTime() - 5 * MIN);
    expect(store.live()).toBe(true);
    expect(lists).toHaveLength(again);
  });

  it('gives way to the range\u2019s count when the tail stops', () => {
    store.loadEvents();
    store.toggleChart();
    store.startLive();
    expect(counts).toHaveLength(2);
    expect(counts[1].bucket).toBe(10);

    store.toggleLive();
    expect(store.live()).toBe(false);
    expect(counts).toHaveLength(3);
    expect(counts[2].bucket).toBe(900);
    expect(store.volumeLive()).toBe(false);
    vi.advanceTimersByTime(60_000);
    expect(counts).toHaveLength(3);                 // the tail's timer went with the tail
  });

  it('asks once, not twice, when a zoom ends the tail', () => {
    store.loadEvents();
    store.toggleChart();
    store.startLive();
    const before = counts.length;

    store.zoomTo(at(11, 15), at(13, 15));
    expect(store.live()).toBe(false);
    expect(counts).toHaveLength(before + 1);
    expect(counts[before].bucket).toBe(60);
  });
});

describe('the chart strip', () => {
  let store: InstanceType<typeof EventsStore>;
  let fixture: ComponentFixture<EventsVolumeStripComponent>;
  let el: HTMLElement;

  /** An element's text, the template's line breaks collapsed — not `\s`, which would take the thin space in a number. */
  const text = (sel: string) => el.querySelector(sel)?.textContent?.replace(/[ \t\r\n]+/g, ' ').trim() ?? null;
  const all = (sel: string) => Array.from(el.querySelectorAll<HTMLElement>(sel));
  const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); };

  /** The strip with an answer up: the day's frame, counted whole. */
  async function open(frame: EventCountsFrameDto | null = dayFrame(), extra: unknown[] = []): Promise<void> {
    localStorage.setItem('Ameto-events-chart-open', '1');
    store = setUp(extra);
    fixture = TestBed.createComponent(EventsVolumeStripComponent);
    el = fixture.nativeElement;
    store.applyFilter('Elapsed > 5');
    if (frame) {
      counts[0].out.next(frame);
      if (!frame.partial && frame.countedFrom === frame.buckets[0]) counts[0].out.complete();
    }
    await settle();
  }

  /** jsdom lays nothing out: the bars are given a box, 10 px a bar from x = 100. */
  function bars(): HTMLElement {
    const b = el.querySelector<HTMLElement>('.vs-bars, .vsp-bars')!;
    b.getBoundingClientRect = () => ({ left: 100, width: 960, top: 0, height: 44, right: 1060, bottom: 44, x: 100, y: 0, toJSON: () => ({}) });
    return b;
  }
  const xOf = (bar: number) => 100 + bar * 10 + 5;
  const pointer = (type: string, bar: number, target: HTMLElement = bars()) =>
    target.dispatchEvent(new MouseEvent(type, { clientX: xOf(bar), bubbles: true, cancelable: true }));
  const key = (k: string, shiftKey = false) => {
    const ev = new KeyboardEvent('keydown', { key: k, shiftKey, bubbles: true, cancelable: true });
    bars().dispatchEvent(ev);
    return ev;
  };

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
  });

  it('takes no room until asked for, and remembers being opened', async () => {
    store = setUp();
    fixture = TestBed.createComponent(EventsVolumeStripComponent);
    el = fixture.nativeElement;
    store.applyFilter('Elapsed > 5');
    counts[0].out.next(dayFrame());
    counts[0].out.complete();
    await settle();
    expect(el.children).toHaveLength(0);

    store.toggleChart();                            // the filter bar's Chart button
    await settle();
    expect(el.querySelector('.vs')).not.toBeNull();
    expect(localStorage.getItem('Ameto-events-chart-open')).toBe('1');

    el.querySelector<HTMLButtonElement>('[aria-label="Hide chart"]')!.click();
    await settle();
    expect(el.querySelector('.vs')).toBeNull();
    expect(localStorage.getItem('Ameto-events-chart-open')).toBe('0');
  });

  it('draws a bar a bucket, stacked by level from the bottom of the scale', async () => {
    await open();
    expect(text('.vs-cap-text')).toBe('9\u202F912 events · 15 min per bar');
    expect(all('.vs-bar')).toHaveLength(96);
    expect(text('.vs-ymax')).toBe('412');

    const incident = all('.vs-bar')[INCIDENT];
    const stack = incident.querySelector<HTMLElement>('.vs-stack')!;
    expect(stack.style.height).toBe('100%');
    // In the DOM bottom-first (the stack is a reversed column): INF, WRN, ERR.
    expect(Array.from(stack.children).map(c => Array.from(c.classList).filter(k => k !== 'vs-seg')))
      .toEqual([['vs-i'], ['vs-w'], ['vs-e']]);
    expect(Array.from(stack.children).map(c => (c as HTMLElement).style.flexGrow)).toEqual(['129', '187', '96']);

    const quiet = all('.vs-bar')[0].querySelector<HTMLElement>('.vs-stack')!;
    expect(parseFloat(quiet.style.height)).toBeCloseTo((100 / 412) * 100, 3);

    expect(text('.vs-tick--l')).toBe('14:30');
    expect(text('.vs-tick--r')).toBe('14:30');
    expect(text('.vs-day')).toBe('13 Dec');
    expect(el.querySelector('[aria-label="Reset zoom"]')!.hasAttribute('disabled')).toBe(true);
  });

  it('draws only the levels the filter picked', async () => {
    await open();
    store.setLevels(new Set(['Error', 'Warning']));
    await settle();
    expect(text('.vs-cap-text')).toBe('283 events · 15 min per bar');
    expect(all('.vs-stack')).toHaveLength(1);
    expect(text('.vs-ymax')).toBe('283');
  });

  it('marks under the bars what the rows on the page cover', async () => {
    await open();
    lists[0].out.next(row('a', at(14, 30)));
    lists[0].out.next(row('b', at(8, 30)));
    lists[0].out.complete();
    await settle();
    const line = el.querySelector<HTMLElement>('.vs-loaded')!;
    expect(parseFloat(line.style.left)).toBeCloseTo(75, 6);      // 08:30 is three quarters of the way
    expect(parseFloat(line.style.width)).toBeCloseTo(25, 6);
  });

  it('says what the bar under the pointer holds', async () => {
    await open();
    pointer('pointermove', INCIDENT);
    await settle();

    const tip = el.querySelector('.vs-tip')!;
    expect(tip.querySelector('b')!.textContent).toBe('13 Dec 11:30 – 11:45');
    expect(Array.from(tip.querySelectorAll('.vs-tip-l')).map(l => l.textContent!.trim()))
      .toEqual(['ERR96', 'WRN187', 'INF129']);
    expect(tip.textContent).toContain('412 events');
    expect(tip.textContent).toContain('Click: go to this time · Drag: zoom in');
    expect(el.querySelector<HTMLElement>('.vs-hover')!.style.left).toBe(`${(INCIDENT / 96) * 100}%`);

    bars().dispatchEvent(new MouseEvent('pointerleave'));
    await settle();
    expect(el.querySelector('.vs-tip')).toBeNull();
  });

  it('moves the list on a click and changes nothing else', async () => {
    await open();
    const before = counts.length;
    pointer('pointerdown', INCIDENT);
    pointer('pointerup', INCIDENT);
    await settle();

    expect(lists[lists.length - 1].q.to).toBe(new Date(at(11, 45) - 1).toISOString());
    expect(store.hasNewer()).toBe(true);
    expect(store.timePreset()).toBe('1d');
    expect(counts).toHaveLength(before);
    expect(el.querySelector('.vs-pill')).toBeNull();
  });

  it('selects on a drag, zooms on "Zoom in", and goes back on "Reset zoom"', async () => {
    await open();
    const listsBefore = lists.length;
    pointer('pointerdown', 81);
    pointer('pointermove', 85);
    pointer('pointermove', 88);
    pointer('pointerup', 88);
    await settle();

    expect(lists).toHaveLength(listsBefore);        // a drag is not a click: the list stays
    const band = el.querySelector<HTMLElement>('.vs-band')!;
    expect(band.style.left).toBe(`${(81 / 96) * 100}%`);
    expect(band.style.width).toBe(`${(8 / 96) * 100}%`);
    // 10:45 to 12:45: seven quiet bars and the incident.
    expect(text('.vs-pill span')).toBe('10:45 – 12:45 · 1\u202F112 events');
    expect(el.querySelector('.vs-tip')).toBeNull();

    el.querySelector<HTMLButtonElement>('.vs-zoom')!.click();
    await settle();
    expect(store.timePreset()).toBe('custom');
    expect(store.customFrom()).toBe('2026-12-13 10:45');
    expect(store.customTo()).toBe('2026-12-13 12:44');
    expect(el.querySelector('.vs-pill')).toBeNull();

    const reset = el.querySelector<HTMLButtonElement>('[aria-label="Reset zoom"]')!;
    expect(reset.disabled).toBe(false);
    expect(reset.classList.contains('on')).toBe(true);
    reset.click();
    await settle();
    expect(store.timePreset()).toBe('1d');
    expect(el.querySelector<HTMLButtonElement>('[aria-label="Reset zoom"]')!.disabled).toBe(true);
  });

  it('selects the same bars dragged right to left', async () => {
    await open();
    pointer('pointerdown', 88);
    pointer('pointermove', 81);
    pointer('pointerup', 81);
    await settle();
    expect(text('.vs-pill span')).toBe('10:45 – 12:45 · 1\u202F112 events');
  });

  it('puts a selection away on a press elsewhere, and on a click in the chart without moving the list', async () => {
    await open();
    const drag = async () => {
      pointer('pointerdown', 10);
      pointer('pointermove', 14);
      pointer('pointerup', 14);
      await settle();
    };
    await drag();
    expect(el.querySelector('.vs-pill')).not.toBeNull();
    document.body.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }));
    await settle();
    expect(el.querySelector('.vs-pill')).toBeNull();

    await drag();
    const before = lists.length;
    pointer('pointerdown', 40);
    pointer('pointerup', 40);
    await settle();
    expect(el.querySelector('.vs-pill')).toBeNull();
    expect(lists).toHaveLength(before);

    // The next click is a click again.
    pointer('pointerdown', 40);
    pointer('pointerup', 40);
    expect(lists).toHaveLength(before + 1);
  });

  it('is walked with the arrow keys: Enter goes to a bar, Shift selects, Enter zooms, Escape lets go', async () => {
    await open();
    expect(key('Escape').defaultPrevented).toBe(false);   // nothing to let go of: the page's key

    key('ArrowLeft');                                      // from nowhere: the newest bar
    await settle();
    expect(el.querySelector('.vs-tip b')!.textContent).toBe('13 Dec 14:15 – 14:30');
    expect(text('.vs-sr')).toBe('13 Dec 14:15 – 14:30, 100 events');

    key('Enter');
    expect(lists[lists.length - 1].q.to).toBeUndefined();  // the newest bar is the head of the list

    key('ArrowLeft', true);
    key('ArrowLeft', true);
    await settle();
    expect(text('.vs-pill span')).toBe('13:45 – 14:30 · 300 events');
    expect(text('.vs-sr')).toBe('Selected 13:45 – 14:30 · 300 events. Enter zooms in.');

    expect(key('Escape').defaultPrevented).toBe(true);
    await settle();
    expect(el.querySelector('.vs-pill')).toBeNull();

    key('Home');
    key('ArrowRight', true);
    key('Enter');
    await settle();
    expect(store.customFrom()).toBe('2026-12-12 14:30');
    expect(store.customTo()).toBe('2026-12-12 14:59');
  });

  it('shows a count still running: what is counted, and blanks where it has not reached', async () => {
    await open(dayFrame({ countedFrom: BUCKETS[40] }));
    // Bars 41 to 96: fifty-five quiet ones and the incident.
    expect(text('.vs-cap-text')).toBe('Counting… 5\u202F912 so far');
    expect(all('.vs-sk')).toHaveLength(40);
    expect(all('.vs-bar')[39].querySelector('.vs-stack')).toBeNull();
    expect(all('.vs-bar')[40].querySelector('.vs-stack')).not.toBeNull();
    expect(el.querySelector('.vs-hatch')).toBeNull();

    pointer('pointermove', 3);
    await settle();
    expect(el.querySelector('.vs-tip')!.textContent).toContain('Not counted yet');
  });

  it('shows a count its budget stopped: how far back it got, and the rest hatched', async () => {
    const reason = 'The count exceeded its 60s budget — narrow the time range or the filter.';
    await open(dayFrame({ countedFrom: BUCKETS[27], partial: reason }));

    expect(text('.vs-cap-text'))
      .toBe('≥ 7\u202F212 events · counted back to 12 Dec 21:15 · narrow the range to see the rest');
    expect(el.querySelector('.vs-cap-text')!.getAttribute('title')).toBe(reason);
    expect(text('.vs-hatch')).toBe('not counted');
    expect(el.querySelector<HTMLElement>('.vs-hatch')!.style.width).toContain(String(27 / 96));
    expect(all('.vs-sk')).toHaveLength(0);
  });

  it('shows why a count of the whole range is a floor, and hatches nothing', async () => {
    const reason = 'A pattern ran out of time on some values.';
    await open(dayFrame({ partial: reason }));

    expect(text('.vs-cap-text')).toBe(`≥ 9\u202F912 events · ${reason}`);
    expect(el.querySelector('.vs-hatch')).toBeNull();
  });

  it('says so when nothing matches', async () => {
    await open(dayFrame({ total: 0, levels: [] }));
    expect(text('.vs-msg')).toBe('No events match the filter in this range');
    expect(text('.vs-cap-text')).toBe('0 events · 15 min per bar');
    expect(all('.vs-bar')).toHaveLength(0);
  });

  it('says why a count failed and offers to ask again, without touching the list', async () => {
    await open(null);
    counts[0].out.error(new Error('Too many searches are running. Try again in a moment.'));
    await settle();

    expect(text('.vs-msg span')).toBe('Could not count the events: Too many searches are running. Try again in a moment.');
    expect(text('.vs-cap-text')).toBe('');
    expect(store.error()).toBeNull();

    el.querySelector<HTMLButtonElement>('.vs-retry')!.click();
    expect(counts).toHaveLength(2);
  });

  it('draws a tail\u2019s last fifteen minutes, the newest bar still filling', async () => {
    await open();
    store.startLive();
    const from = NOW.getTime() - 15 * MIN;
    const points = Array.from({ length: 90 }, () => 2);
    counts[counts.length - 1].out.next({
      bucketSeconds: 10,
      buckets: points.map((_, i) => from + i * 10_000),
      countedFrom: from,
      total: 180,
      levels: [{ level: 'Information', count: 180, points }],
    });
    await settle();

    expect(text('.vs-cap-text')).toBe('Live · last 15 min · 10 s per bar');
    const drawn = all('.vs-bar');
    expect(drawn).toHaveLength(90);
    expect(drawn[89].classList.contains('vs-bar--now')).toBe(true);
    expect(drawn[88].classList.contains('vs-bar--now')).toBe(false);
    expect(el.querySelector('.vs-loaded')).toBeNull();
  });

  it('keeps a selection on its bars when the window moves on by a few of them', async () => {
    await open();
    store.startLive();
    const tail = (from: number): EventCountsFrameDto => {
      const points = Array.from({ length: 90 }, () => 2);
      return {
        bucketSeconds: 10, buckets: points.map((_, i) => from + i * 10_000), countedFrom: from,
        total: 180, levels: [{ level: 'Information', count: 180, points }],
      };
    };
    const answer = (from: number) => {
      const call = counts[counts.length - 1];
      call.out.next(tail(from));
      call.out.complete();
    };
    const from = NOW.getTime() - 15 * MIN;
    answer(from);
    await settle();

    // Ninety bars in the 960 px box: bars 10 to 12.
    const drag = (type: string, bar: number) =>
      bars().dispatchEvent(new MouseEvent(type, { clientX: 100 + (bar + 0.5) * (960 / 90), bubbles: true, cancelable: true }));
    drag('pointerdown', 10);
    drag('pointermove', 12);
    drag('pointerup', 12);
    await settle();
    const band = () => el.querySelector<HTMLElement>('.vs-band');
    expect(band()!.style.left).toBe(`${(10 / 90) * 100}%`);
    expect(band()!.style.width).toBe(`${(3 / 90) * 100}%`);

    // Twenty seconds on the tail is asked again: the same bars, two places to the left.
    store.retryVolume();
    answer(from + 20_000);
    await settle();
    expect(band()!.style.left).toBe(`${(8 / 90) * 100}%`);
    expect(band()!.style.width).toBe(`${(3 / 90) * 100}%`);

    // What has gone off the left edge is no longer selected; the rest is.
    store.retryVolume();
    answer(from + 110_000);
    await settle();
    expect(band()!.style.left).toBe('0%');
    expect(band()!.style.width).toBe(`${(2 / 90) * 100}%`);

    store.retryVolume();
    answer(from + 160_000);
    await settle();
    expect(band()).toBeNull();
  });

  it('drops a selection when the bars become another window\u2019s', async () => {
    await open();
    pointer('pointerdown', 81);
    pointer('pointermove', 85);
    pointer('pointerup', 85);
    await settle();
    expect(el.querySelector('.vs-band')).not.toBeNull();

    // The same question asked again, answered with a window half a bar on: not the same bars.
    store.retryVolume();
    const moved = dayFrame({ buckets: BUCKETS.map(b => b + 7 * MIN), countedFrom: BUCKETS[0] + 7 * MIN });
    counts[counts.length - 1].out.next(moved);
    counts[counts.length - 1].out.complete();
    await settle();
    expect(el.querySelector('.vs-band')).toBeNull();
  });

  it('is not there for an aggregation', async () => {
    await open();
    store.applyFilter('select count(*) group by @l');
    await settle();
    expect(el.querySelector('.vs, .vsp')).toBeNull();
  });

  it('is a row of joined bars on a phone, and a tap moves the list', async () => {
    const phone = { phone: signal(true), tablet: signal(false), coarse: signal(true) };
    await open(dayFrame(), [{ provide: ViewportService, useValue: phone }]);

    expect(el.querySelector('.vs')).toBeNull();
    expect(all('.vsp .vs-bar')).toHaveLength(48);
    expect(text('.vsp-cap')).toBe('9.9K · 1 d');

    // 20 px a bar now; the 43rd joins 11:30 – 11:45, the incident, and 11:45 – 12:00.
    bars().dispatchEvent(new MouseEvent('click', { clientX: 100 + 42 * 20 + 10, bubbles: true }));
    expect(lists[lists.length - 1].q.to).toBe(new Date(at(12, 0) - 1).toISOString());
    expect(store.hasNewer()).toBe(true);
  });

  it('draws nothing on a phone until there is a count, nor during a tail', async () => {
    const phone = { phone: signal(true), tablet: signal(false), coarse: signal(true) };
    await open(null, [{ provide: ViewportService, useValue: phone }]);
    expect(el.querySelector('.vsp')).toBeNull();

    counts[0].out.next(dayFrame());
    await settle();
    expect(el.querySelector('.vsp')).not.toBeNull();

    store.startLive();
    await settle();
    expect(el.querySelector('.vsp')).toBeNull();
  });
});

describe('the Services menu of the filter bar', () => {
  it('shares its services out of the rows on the page, not out of the range', async () => {
    let opened: { data: { counts: Record<string, number>; total: number } } | undefined;
    const dropdown = {
      open: (_component: unknown, config: typeof opened) => {
        opened = config;
        return { closed: Promise.resolve(undefined), close: () => undefined };
      },
    };
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
    const store = setUp([{ provide: DropdownService, useValue: dropdown }]);
    const fixture = TestBed.createComponent(EventsFilterBarComponent);

    store.loadEvents();
    const of = (id: string, service: string) => ({ ...row(id, at(14, 0)), '@service': service }) as EventDto;
    for (const r of [of('a', 'payments-api'), of('b', 'payments-api'), of('c', 'orders-api')]) lists[0].out.next(r);
    lists[0].out.complete();
    counts[0].out.next(dayFrame());
    counts[0].out.complete();
    expect(store.allLevelsCount()).toBe(DAY_TOTAL);  // the range holds thousands

    await fixture.componentInstance.openServices(document.body);
    expect(opened!.data.counts).toEqual({ 'payments-api': 2, 'orders-api': 1 });
    expect(opened!.data.total).toBe(3);
  });
});
