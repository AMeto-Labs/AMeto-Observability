import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController, TestRequest } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { AuthService } from '../../../../../core/services/auth.service';
import { EventDto } from '../../../../../core/models/event.model';
import { LogDeletionPreview, LogDeletionRow } from '../../../../../core/models/log-deletion.model';
import { SearchHistoryDto } from '../../../../../core/models/search-history.model';
import { SettingsDirtyService } from '../../../settings-dirty.service';
import { RetentionSectionComponent } from '../retention-section';
import { DeleteEventsCardComponent, HISTORY_POLL_MS, NO_ANSWER, fmtAbout, fmtCount, rangeLabel } from './delete-events-card';

/** The moment the approved board is drawn at, in the browser's own zone. */
const NOW = new Date(2026, 11, 13, 14, 30, 20);

/** A moment in the browser's own zone, as the server writes it. */
const at = (year: number, month: number, day: number, hour = 0, minute = 0, second = 0): string =>
  new Date(year, month - 1, day, hour, minute, second).toISOString();

/** The last of a minute's ten million ticks, as the server reads an inclusive `to`: `…:59.9999999Z`. */
const lastTick = (year: number, month: number, day: number, hour: number, minute: number): string =>
  new Date(year, month - 1, day, hour, minute, 59, 999).toISOString().replace('.999Z', '.9999999Z');

const HEALTHZ = "@service = 'gateway' and RequestPath like '/healthz%'";
const DELETIONS = '/api/events/deletions';
const PREVIEW = '/api/events/deletions/preview';

/** A thin space, as a count in full is grouped. */
const T = '\u202F';

function sample(n: number, over: Partial<EventDto> = {}): EventDto {
  return {
    '@t': at(2026, 12, 13, 14, 29, 58 - n),
    '@mt': 'HTTP GET {RequestPath} responded {StatusCode} in {Elapsed} ms',
    '@l': 'Information',
    '@service': 'gateway',
    id: `ev-${n}`,
    props: { RequestPath: '/healthz', StatusCode: 200, Elapsed: 0.4 },
    ...over,
  };
}

/** The preview of the approved board. */
function board(over: Partial<LogDeletionPreview> = {}): LogDeletionPreview {
  return {
    preview: 7,
    filter: HEALTHZ,
    from: at(2026, 12, 10, 23, 30),   // the range begins before the first match: the two are told apart
    to: at(2026, 12, 13, 14, 30, 59),
    allStored: false,
    events: 1_482_906,
    services: 1,
    firstEvent: at(2026, 12, 11, 0, 0, 2),
    lastEvent: at(2026, 12, 13, 14, 29, 58),
    files: 31,
    bytes: Math.round(2.4 * 1024 ** 3),
    seconds: 360,
    chartFrom: at(2026, 12, 11),
    bucketSeconds: 3750,
    counts: Array.from({ length: 60 }, () => 24_715),
    samples: [sample(0), sample(1), sample(2), sample(3)],
    ...over,
  };
}

function deletion(id: number, over: Partial<LogDeletionRow> = {}): LogDeletionRow {
  return {
    id, at: at(2026, 12, 2, 9, 12), user: 'ruslan', filter: "@service = 'load-test'",
    from: at(2026, 12, 1), to: at(2026, 12, 2), allStored: true, events: 12_044_118,
    filesTotal: 40, filesDone: 40, filesLeft: 0, state: 'done', finishedAt: at(2026, 12, 2, 9, 30),
    ...over,
  };
}

/** The history of the approved boards: one writing its files, two done. */
function history(): LogDeletionRow[] {
  return [
    deletion(3, {
      at: at(2026, 12, 13, 14, 31), filter: HEALTHZ, from: at(2026, 12, 11), to: at(2026, 12, 13, 14, 30),
      allStored: false, events: 1_482_906, filesTotal: 31, filesDone: 19, state: 'running', finishedAt: null,
    }),
    deletion(2),
    deletion(1, {
      at: at(2026, 11, 28, 17, 40), filter: 'CardNumber is not null', from: at(2026, 11, 27), to: at(2026, 11, 28, 17, 39),
      allStored: false, events: 214, filesTotal: 2, filesDone: 2,
    }),
  ];
}

describe('Settings → Retention: the Delete events card', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<DeleteEventsCardComponent>;

  const el = () => fixture.nativeElement as HTMLElement;
  const clean = (s: string | null | undefined) => (s ?? '').replace(/[ \n]+/g, ' ').trim();
  const text = (selector: string) => clean(el().querySelector(selector)?.textContent);
  const one = <E extends HTMLElement = HTMLElement>(selector: string) => el().querySelector<E>(selector);
  const all = <E extends HTMLElement = HTMLElement>(selector: string) => [...el().querySelectorAll<E>(selector)];

  const filterField = () => one<HTMLTextAreaElement>('textarea.filter-input')!;
  const whens = () => all<HTMLInputElement>('.when input');
  const chip = (label: string) => all<HTMLButtonElement>('.chip').find(c => clean(c.textContent) === label)!;
  const previewButton = () => one<HTMLButtonElement>('.preview-btn')!;
  const deleteButton = () => one<HTMLButtonElement>('.delete-btn');
  const rows = () => all('.grid .row').map(r => [...r.querySelectorAll(':scope > span')].map(c => clean(c.childNodes[0]?.textContent)));
  const dialog = () => one('[role="dialog"]');
  const confirmInput = () => one<HTMLInputElement>('.confirm-input')!;
  const confirmButtons = () => all<HTMLButtonElement>('.confirm-actions .btn');

  async function mount(deletions: LogDeletionRow[] | 'fails' = [], recent: string[] = []): Promise<void> {
    fixture = TestBed.createComponent(DeleteEventsCardComponent);
    await fixture.whenStable();
    const list = http.expectOne(DELETIONS);
    expect(list.request.method).toBe('GET');
    if (deletions === 'fails') list.flush('no', { status: 500, statusText: 'Server Error' });
    else list.flush({ deletions });
    http.expectOne('/api/search-history?scope=logs').flush({ pinned: [], recent } satisfies SearchHistoryDto);
    await fixture.whenStable();
  }

  async function type(field: HTMLInputElement | HTMLTextAreaElement, value: string): Promise<void> {
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  }

  async function click(target: HTMLElement): Promise<void> {
    target.click();
    await fixture.whenStable();
  }

  /** The preview the card has just asked for. */
  const asked = (): TestRequest => {
    const req = http.expectOne(PREVIEW);
    expect(req.request.method).toBe('POST');
    return req;
  };

  /** A filter, the last seven days, Preview, and the server's answer. */
  async function previewed(answer: LogDeletionPreview = board()): Promise<void> {
    await type(filterField(), answer.filter);
    await click(chip('7d'));
    await click(previewButton());
    asked().flush(answer);
    await fixture.whenStable();
  }

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    vi.setSystemTime(NOW);
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    fixture?.destroy();
    http.verify();
    vi.useRealTimers();
  });

  // ── What it shows before anything is asked ─────────────────────────────────

  it('says what it does, and waits for a filter and a range before it previews', async () => {
    await mount();

    expect(text('.card__title')).toBe('Delete events');
    expect(one('.card__title lucide-icon')).not.toBeNull();
    expect(text('.sublabel')).toBe(
      'Removes the events that match a filter in a time range. Administrators only. Deleted events cannot be restored.');
    expect(whens().map(i => i.type)).toEqual(['datetime-local', 'datetime-local']);
    expect(all('.when > span').map(s => clean(s.textContent))).toEqual(['From', 'To']);
    expect(all('.chip').map(c => clean(c.textContent))).toEqual(['1d', '3d', '7d', 'All stored']);
    expect(all('.chip').map(c => c.getAttribute('aria-pressed'))).toEqual(['false', 'false', 'false', 'false']);
    expect(clean(previewButton().textContent)).toBe('Preview');
    expect(previewButton().disabled).toBe(true);
    expect(one('.result')).toBeNull();
    expect(deleteButton()).toBeNull();
    expect(dialog()).toBeNull();
    expect(text('.history .caption')).toBe('History');
    expect(text('.none')).toBe('No events have been deleted by a filter.');

    // A filter alone is not enough, nor a range alone.
    await type(filterField(), HEALTHZ);
    expect(previewButton().disabled).toBe(true);
    await type(filterField(), '   ');
    await click(chip('1d'));
    expect(previewButton().disabled).toBe(true);
    await type(filterField(), HEALTHZ);
    expect(previewButton().disabled).toBe(false);

    // One end of two is not a range.
    await type(whens()[1], '');
    expect(previewButton().disabled).toBe(true);
    await type(whens()[1], '2026-12-13T14:30');
    await type(whens()[0], '');
    expect(previewButton().disabled).toBe(true);
  });

  it('lists each deletion as the boards draw it, the one writing its files with how far it is', async () => {
    await mount(history());

    expect(all('.grid .head span').map(s => clean(s.textContent))).toEqual(['When', 'Who', 'Filter', 'Range', 'Events', 'State']);
    expect(rows()).toEqual([
      ['13 Dec 2026 14:31', 'ruslan', HEALTHZ, '11–13 Dec', `1${T}482${T}906`, 'Rewriting files 19 of 31'],
      ['2 Dec 2026 09:12', 'ruslan', "@service = 'load-test'", 'all stored', `12${T}044${T}118`, 'Done'],
      ['28 Nov 2026 17:40', 'ruslan', 'CardNumber is not null', '27–28 Nov', '214', 'Done'],
    ]);
    expect(one('.none')).toBeNull();

    // A filter longer than its column is whole on hover, and so are a range's two ends.
    const first = all('.grid .row')[0];
    expect(first.querySelector('.filter')!.getAttribute('title')).toBe(HEALTHZ);
    expect(first.querySelectorAll(':scope > span')[3].getAttribute('title')).toBe('11 Dec 2026 00:00 – 13 Dec 2026 14:30');
    expect(all('.grid .row')[1].querySelectorAll(':scope > span')[3].getAttribute('title')).toBe('Everything stored at the time');

    // Only the one that is writing files has a bar, and it is as long as the files done.
    const bars = all('.grid .progress');
    expect(bars).toHaveLength(1);
    expect(first.contains(bars[0])).toBe(true);
    expect(bars[0].getAttribute('role')).toBe('progressbar');
    expect([bars[0].getAttribute('aria-valuenow'), bars[0].getAttribute('aria-valuemax')]).toEqual(['19', '31']);
    expect(bars[0].querySelector<HTMLElement>('i')!.style.width).toBe('61%');
    expect(all('.grid .row').map(r => r.classList.contains('running'))).toEqual([true, false, false]);
    expect(all('.grid .state').map(s => s.className)).toEqual(['state state--running', 'state state--done', 'state state--done']);

    http.expectNone(DELETIONS);
  });

  it('says of a deletion that could not finish what is left of it', async () => {
    await mount([
      deletion(4, { state: 'incomplete', filesTotal: 9, filesDone: 7, filesLeft: 2 }),
      deletion(3, { state: 'incomplete', filesTotal: 9, filesDone: 8, filesLeft: 1 }),
      deletion(2, { state: 'stopped', filesTotal: 9, filesDone: 3, filesLeft: 0 }),
      deletion(1, { state: 'running', filesTotal: 10, filesDone: 4, filesLeft: 1, finishedAt: null }),
    ]);

    const states = all('.grid .state');
    expect(states.map(s => clean(s.childNodes[0].textContent))).toEqual([
      'Incomplete — 2 files not rewritten', 'Incomplete — 1 file not rewritten', 'Stopped', 'Rewriting files 4 of 10',
    ]);
    expect(states.map(s => s.getAttribute('title'))).toEqual([
      'The events are hidden from every answer, but 2 files could not be rewritten: the events stay on the disk there until the files pass their term.',
      'The events are hidden from every answer, but 1 file could not be rewritten: the events stay on the disk there until the files pass their term.',
      'After a restart the server could not read this filter. The events in the files not yet rewritten are shown again.',
      null,
    ]);
    expect(states.map(s => s.className.split(' ')[1])).toEqual(['state--incomplete', 'state--incomplete', 'state--stopped', 'state--running']);
    // A file left as it is is a file the deletion is done with: the bar counts it.
    expect(one<HTMLElement>('.grid .progress i')!.style.width).toBe('50%');
    expect(all('.grid .progress')).toHaveLength(1);
  });

  it('says so when the history cannot be read', async () => {
    await mount('fails');

    expect(text('.history .sublabel.err')).toBe('The history could not be loaded.');
    expect(one('.history .sublabel.err')!.getAttribute('role')).toBe('alert');
    expect(one('.grid')).toBeNull();

    // It is asked for again while the card is open —
    vi.advanceTimersByTime(HISTORY_POLL_MS - 1);
    http.expectNone(DELETIONS);
    vi.advanceTimersByTime(1);
    http.expectOne(DELETIONS).flush('no', { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(text('.history .sublabel.err')).toBe('The history could not be loaded.');

    // — and shown when it comes. With nothing writing files, that is the last read.
    vi.advanceTimersByTime(HISTORY_POLL_MS);
    http.expectOne(DELETIONS).flush({ deletions: [deletion(2)] });
    await fixture.whenStable();
    expect(one('.history .sublabel.err')).toBeNull();
    expect(rows()).toHaveLength(1);
    vi.advanceTimersByTime(10 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('says it is loading until the history is there', async () => {
    fixture = TestBed.createComponent(DeleteEventsCardComponent);
    await fixture.whenStable();

    expect(text('.history .sublabel')).toBe('Loading…');
    expect(one('.grid')).toBeNull();

    http.expectOne(DELETIONS).flush({ deletions: [] });
    http.expectOne('/api/search-history?scope=logs').flush({ pinned: [], recent: [] });
    await fixture.whenStable();
    expect(one('.history .sublabel')).toBeNull();
  });

  // ── The history while files are written again ──────────────────────────────

  it('reads the history again every three seconds while a deletion writes its files, and no longer', async () => {
    expect(HISTORY_POLL_MS).toBe(3000);
    await mount(history());

    vi.advanceTimersByTime(HISTORY_POLL_MS - 1);
    http.expectNone(DELETIONS);
    vi.advanceTimersByTime(1);
    const moved = history();
    moved[0] = { ...moved[0], filesDone: 25, filesLeft: 2 };
    http.expectOne(DELETIONS).flush({ deletions: moved });
    await fixture.whenStable();
    expect(rows()[0][5]).toBe('Rewriting files 25 of 31');
    // The bar is of the files done with — a file left as it is is one of them — and says as much as it draws.
    expect(one('.grid .progress')!.getAttribute('aria-label')).toBe('Files done with');
    expect(one('.grid .progress')!.getAttribute('aria-valuenow')).toBe('27');
    expect(one<HTMLElement>('.grid .progress i')!.style.width).toBe('87%');

    // A read that fails changes nothing on the screen, and the next tick asks again.
    vi.advanceTimersByTime(HISTORY_POLL_MS);
    http.expectOne(DELETIONS).flush('no', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();
    expect(rows()[0][5]).toBe('Rewriting files 25 of 31');
    expect(one('.history .sublabel.err')).toBeNull();

    vi.advanceTimersByTime(HISTORY_POLL_MS);
    const done = history();
    done[0] = { ...done[0], filesDone: 31, state: 'done', finishedAt: at(2026, 12, 13, 14, 37) };
    http.expectOne(DELETIONS).flush({ deletions: done });
    await fixture.whenStable();
    expect(rows()[0][5]).toBe('Done');
    expect(all('.grid .progress')).toHaveLength(0);

    vi.advanceTimersByTime(10 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('asks once for a history whose answer is slow, and passes over the ticks meanwhile', async () => {
    await mount(history());

    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);
    const slow = http.expectOne(DELETIONS);   // three ticks, one read
    slow.flush({ deletions: history() });
    await fixture.whenStable();

    // The ticks that found it on its way asked for nothing: the next tick asks.
    http.expectNone(DELETIONS);
    vi.advanceTimersByTime(HISTORY_POLL_MS);
    http.expectOne(DELETIONS).flush({ deletions: [deletion(2)] });
    await fixture.whenStable();
    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('does not read the history of a card that has been closed', async () => {
    await mount(history());

    fixture.destroy();
    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);

    http.expectNone(DELETIONS);
  });

  it('a history still on its way when the card is closed is not waited for', async () => {
    fixture = TestBed.createComponent(DeleteEventsCardComponent);
    await fixture.whenStable();
    const list = http.expectOne(DELETIONS);
    http.expectOne('/api/search-history?scope=logs').flush({ pinned: [], recent: [] });

    fixture.destroy();

    expect(list.cancelled).toBe(true);
    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('with nothing writing files, reads the history once', async () => {
    await mount([deletion(2), deletion(1, { state: 'incomplete', filesLeft: 1, filesDone: 39 })]);

    vi.advanceTimersByTime(10 * HISTORY_POLL_MS);

    http.expectNone(DELETIONS);
  });

  // ── The form ───────────────────────────────────────────────────────────────

  it('takes the filter the Logs page ran last, when there is one', async () => {
    await mount([], ["@l = 'Error' and @service = 'billing'", 'older']);

    const link = one<HTMLButtonElement>('.fld .link')!;
    expect(clean(link.textContent)).toBe('Use the filter from Logs');
    expect(link.getAttribute('title')).toBe("@l = 'Error' and @service = 'billing'");

    await click(link);

    expect(filterField().value).toBe("@l = 'Error' and @service = 'billing'");
    await click(chip('1d'));
    expect(previewButton().disabled).toBe(false);
  });

  it('offers no filter from Logs to somebody who has run none', async () => {
    await mount([], []);

    expect(one('.fld .link')).toBeNull();
  });

  it.each([
    ['1d', '2026-12-12T14:30'],
    ['3d', '2026-12-10T14:30'],
    ['7d', '2026-12-06T14:30'],
  ])('a quick range of %s is from then to now, written into the two ends', async (label, from) => {
    await mount();
    await type(filterField(), HEALTHZ);

    await click(chip(label));

    expect(whens().map(i => i.value)).toEqual([from, '2026-12-13T14:30']);
    expect(whens().map(i => i.disabled)).toEqual([false, false]);
    expect(all('.chip').filter(c => c.getAttribute('aria-pressed') === 'true').map(c => clean(c.textContent))).toEqual([label]);
    expect(chip(label).classList.contains('on')).toBe(true);

    await click(previewButton());
    // The To minute is in the range whole, as on the Logs page.
    const [y, mo, d] = from.slice(0, 10).split('-').map(Number);
    expect(asked().request.body).toEqual({
      filter: HEALTHZ,
      from: new Date(y, mo - 1, d, 14, 30).toISOString(),
      to: lastTick(2026, 12, 13, 14, 30),
    });
  });

  it('a range typed by hand is nobody\'s quick range', async () => {
    await mount();
    await type(filterField(), `  ${HEALTHZ}  `);
    await click(chip('3d'));

    await type(whens()[0], '2026-12-11T00:00');
    expect(all('.chip').map(c => c.getAttribute('aria-pressed'))).toEqual(['false', 'false', 'false', 'false']);
    await click(chip('3d'));
    await type(whens()[1], '2026-12-13T14:29');
    expect(all('.chip').map(c => c.getAttribute('aria-pressed'))).toEqual(['false', 'false', 'false', 'false']);
    expect(whens().map(i => i.value)).toEqual(['2026-12-10T14:30', '2026-12-13T14:29']);

    await click(previewButton());

    expect(asked().request.body).toEqual({
      filter: HEALTHZ,
      from: new Date(2026, 11, 10, 14, 30).toISOString(),
      to: lastTick(2026, 12, 13, 14, 29),
    });
  });

  it('everything stored has no ends', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('7d'));

    await click(chip('All stored'));

    expect(whens().map(i => i.value)).toEqual(['', '']);
    expect(whens().map(i => i.disabled)).toEqual([true, true]);
    expect(chip('All stored').getAttribute('aria-pressed')).toBe('true');
    expect(previewButton().disabled).toBe(false);

    await click(previewButton());
    expect(asked().request.body).toEqual({ filter: HEALTHZ, allStored: true });

    // And a quick range after it has its ends again.
    await click(chip('1d'));
    expect(whens().map(i => i.disabled)).toEqual([false, false]);
    expect(whens()[0].value).toBe('2026-12-12T14:30');
  });

  it('Enter in the filter previews, when there is something to preview', async () => {
    await mount();
    const enter = () => {
      filterField().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      return fixture.whenStable();
    };

    await type(filterField(), HEALTHZ);
    await enter();
    http.expectNone(PREVIEW);   // no range yet

    await type(filterField(), '   ');
    await click(chip('All stored'));
    await enter();
    http.expectNone(PREVIEW);   // a range, and a filter that says nothing

    await type(filterField(), HEALTHZ);
    await enter();
    const first = asked();
    await enter();              // and not twice while it counts
    http.expectNone(PREVIEW);
    first.flush(board());
  });

  // ── The preview ────────────────────────────────────────────────────────────

  it('shows what a preview counted as the board draws it', async () => {
    await mount();

    await previewed();

    // What is said aloud is the count and its line — not the chart, the sample and the link under them.
    expect(one('.result__head')!.getAttribute('role')).toBe('status');
    expect(one('.result')!.getAttribute('role')).toBeNull();
    expect(text('.headline')).toBe(`1${T}482${T}906 events match`);
    expect(text('.details')).toBe('1 service · 11 Dec 00:00 – 13 Dec 14:29 · 31 files to rewrite, about 2.4 GB');
    expect(one('.bars')!.getAttribute('aria-label')).toBe('Matching events over time');
    expect(all<HTMLElement>('.bars i').map(b => b.style.height)).toEqual(Array.from({ length: 60 }, () => '100%'));
    expect(text('.samples .caption')).toBe('Sample');
    expect(all('.sample').map(s => [...s.children].map(c => clean(c.textContent)))).toEqual([
      ['13 Dec 14:29:58', 'INF', 'gateway', 'HTTP GET /healthz responded 200 in 0.4 ms'],
      ['13 Dec 14:29:57', 'INF', 'gateway', 'HTTP GET /healthz responded 200 in 0.4 ms'],
      ['13 Dec 14:29:56', 'INF', 'gateway', 'HTTP GET /healthz responded 200 in 0.4 ms'],
      ['13 Dec 14:29:55', 'INF', 'gateway', 'HTTP GET /healthz responded 200 in 0.4 ms'],
    ]);
    expect(clean(deleteButton()!.textContent)).toBe(`Delete 1${T}482${T}906 events…`);
    expect(deleteButton()!.classList.contains('danger')).toBe(true);

    const link = one<HTMLAnchorElement>('.result a.open')!;
    expect(clean(link.textContent)).toBe('Open in Logs');
    expect([link.target, link.rel]).toEqual(['_blank', 'noopener']);
    const url = new URL(link.href, 'http://localhost');
    expect(url.pathname).toBe('/events');
    expect(Object.fromEntries(url.searchParams)).toEqual({
      filter: HEALTHZ, preset: 'custom', from: '2026-12-10 23:30', to: '2026-12-13 14:30',
    });
  });

  it('draws each bar against the tallest, and none too low to see', async () => {
    await mount();
    const counts = Array.from({ length: 60 }, () => 0);
    counts[1] = 1000; counts[2] = 500; counts[3] = 1; counts[59] = 250;

    await previewed(board({ counts }));

    const heights = all<HTMLElement>('.bars i').map(b => b.style.height);
    expect(heights).toHaveLength(60);
    expect([heights[0], heights[1], heights[2], heights[3], heights[59]]).toEqual(['0%', '100%', '50%', '4%', '25%']);
  });

  it('colours a sample by its level and renders its message from the template', async () => {
    await mount();

    await previewed(board({
      samples: [
        sample(0, { '@l': 'Error', '@mt': 'Card {CardNumber} <b>refused</b>', props: { CardNumber: '<4111>' }, '@service': 'billing' }),
        sample(1, { '@l': 'Warning', '@service': undefined }),
      ],
    }));

    const samples = all('.sample');
    expect(samples.map(s => s.querySelector('.s-level')!.className)).toEqual(['s-level lvl-error', 's-level lvl-warning']);
    expect(samples.map(s => clean(s.querySelector('.s-level')!.textContent))).toEqual(['ERR', 'WRN']);
    expect(samples.map(s => clean(s.querySelector('.s-service')!.textContent))).toEqual(['billing', '']);
    // What an event says is text, whatever it looks like.
    expect(clean(samples[0].querySelector('.s-msg')!.textContent)).toBe('Card <4111> <b>refused</b>');
    expect(samples[0].querySelector('.s-msg b')).toBeNull();
  });

  it('says one event, one file and several services as they are', async () => {
    await mount();

    await previewed(board({ events: 1, files: 1, services: 2, seconds: 1, bytes: 512, samples: [sample(0)] }));

    expect(text('.headline')).toBe('1 event matches');
    expect(text('.details')).toBe('2 services · 11 Dec 00:00 – 13 Dec 14:29 · 1 file to rewrite, about 512 B');
    expect(clean(deleteButton()!.textContent)).toBe('Delete 1 event…');

    await click(deleteButton()!);

    expect(text('.modal__title')).toBe('Delete 1 event?');
    expect(text('.confirm-text')).toBe(
      'It disappears from search at once and cannot be restored. The disk space returns as 1 file is rewritten — less than a minute.');
    expect(text('.confirm-fld > span')).toBe('Type 1 to confirm');
  });

  it('a preview of everything stored opens Logs from the first match to the last', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('All stored'));
    await click(previewButton());
    asked().flush(board({
      allStored: true, from: '0001-01-01T00:00:00+00:00', to: at(2026, 12, 13, 14, 30, 20),
      firstEvent: at(2025, 11, 3, 8, 15, 30), lastEvent: at(2026, 12, 13, 14, 29, 58),
    }));
    await fixture.whenStable();

    // A year that is not this one is said.
    expect(text('.details')).toBe('1 service · 3 Nov 2025 08:15 – 13 Dec 14:29 · 31 files to rewrite, about 2.4 GB');
    const url = new URL(one<HTMLAnchorElement>('.result a.open')!.href, 'http://localhost');
    expect(Object.fromEntries(url.searchParams)).toEqual({
      filter: HEALTHZ, preset: 'custom', from: '2025-11-03 08:15', to: '2026-12-13 14:29',
    });
  });

  it('a preview that matches nothing says so and offers nothing to delete', async () => {
    await mount();

    await previewed(board({
      events: 0, services: 0, files: 0, bytes: 0, seconds: 0, firstEvent: null, lastEvent: null,
      counts: Array.from({ length: 60 }, () => 0), samples: [],
    }));

    expect(text('.headline')).toBe('No events match');
    expect(one('.details')).toBeNull();
    expect(one('.bars')).toBeNull();
    expect(one('.samples')).toBeNull();
    expect(one('.result a.open')).toBeNull();
    expect(deleteButton()).toBeNull();
  });

  it('says it is counting, and counts one preview at a time', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('7d'));

    await click(previewButton());

    expect(clean(previewButton().textContent)).toBe('Counting…');
    expect(previewButton().disabled).toBe(true);
    const req = asked();
    await click(previewButton());
    http.expectNone(PREVIEW);

    req.flush(board());
    await fixture.whenStable();
    expect(clean(previewButton().textContent)).toBe('Preview');
    expect(previewButton().disabled).toBe(false);
  });

  it.each([
    ['the filter', async () => type(filterField(), "@service = 'kiosk'")],
    ['the first end of the range', async () => type(whens()[0], '2026-12-01T00:00')],
    ['the last end of the range', async () => type(whens()[1], '2026-12-13T12:00')],
    ['a quick range', async () => click(chip('1d'))],
  ])('an edit of %s takes the preview off the screen: it is no longer what the server holds', async (_what, edit) => {
    await mount();
    await previewed();
    expect(deleteButton()).not.toBeNull();

    await edit();

    expect(one('.result')).toBeNull();
    expect(deleteButton()).toBeNull();
    http.expectNone(PREVIEW);
  });

  it('an edit while it counts drops the count', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('7d'));
    await click(previewButton());
    const req = asked();

    await type(filterField(), "@service = 'kiosk'");

    expect(req.cancelled).toBe(true);
    expect(clean(previewButton().textContent)).toBe('Preview');
    expect(previewButton().disabled).toBe(false);
    expect(one('.result')).toBeNull();

    // And the next one is the form's as it stands.
    await click(previewButton());
    expect(asked().request.body.filter).toBe("@service = 'kiosk'");
  });

  it('a card that is closed while it counts drops the count', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('7d'));
    await click(previewButton());
    const req = asked();

    fixture.destroy();

    expect(req.cancelled).toBe(true);
  });

  // ── What a preview is refused for ──────────────────────────────────────────

  it('shows a refused filter by the filter', async () => {
    await mount();
    await type(filterField(), 'select count(*) from events');
    await click(chip('7d'));
    await click(previewButton());

    asked().flush(
      { error: 'A statement cannot be used to delete events: write the filter alone.', field: 'filter' },
      { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(text('.actions .error')).toBe('A statement cannot be used to delete events: write the filter alone.');
    expect(one('.actions .error')!.getAttribute('role')).toBe('alert');
    expect(one('.filter-frame')!.classList.contains('bad')).toBe(true);
    expect(filterField().getAttribute('aria-invalid')).toBe('true');
    expect(whens().map(i => i.getAttribute('aria-invalid'))).toEqual([null, null]);
    expect(one('.result')).toBeNull();
    expect(previewButton().disabled).toBe(false);

    // The next edit is another question.
    await type(filterField(), HEALTHZ);
    expect(one('.actions .error')).toBeNull();
    expect(one('.filter-frame')!.classList.contains('bad')).toBe(false);
  });

  it('shows a refused range by the range', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await type(whens()[0], '2026-12-13T00:00');
    await type(whens()[1], '2026-12-11T00:00');
    await click(previewButton());

    asked().flush({ error: "'from' is later than 'to'.", field: 'range' }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(text('.actions .error')).toBe("'from' is later than 'to'.");
    expect(whens().map(i => i.getAttribute('aria-invalid'))).toEqual(['true', 'true']);
    expect(one('.filter-frame')!.classList.contains('bad')).toBe(false);
    expect(filterField().getAttribute('aria-invalid')).toBeNull();
  });

  it('shows a refusal that names no field, and one that says nothing', async () => {
    await mount();
    await type(filterField(), HEALTHZ);
    await click(chip('7d'));

    await click(previewButton());
    asked().flush({ error: 'Another deletion is still running. Wait until it is done.' }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(text('.actions .error')).toBe('Another deletion is still running. Wait until it is done.');
    expect(one('.filter-frame')!.classList.contains('bad')).toBe(false);
    expect(whens().map(i => i.getAttribute('aria-invalid'))).toEqual([null, null]);

    await click(previewButton());
    expect(one('.actions .error')).toBeNull();   // asked again: the last answer is not this one's
    asked().flush({ error: 'x', field: 'events' }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();
    expect(text('.actions .error')).toBe('x');
    expect(one('.filter-frame')!.classList.contains('bad')).toBe(false);
    expect(whens().map(i => i.getAttribute('aria-invalid'))).toEqual([null, null]);

    await click(previewButton());
    asked().flush('', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();
    expect(text('.actions .error')).toBe('The preview failed.');
  });

  // ── The confirmation ───────────────────────────────────────────────────────

  it('asks for the count to be typed, and deletes what was previewed', async () => {
    await mount();
    await previewed();

    await click(deleteButton()!);

    expect(dialog()).not.toBeNull();
    expect(text('.modal__title')).toBe(`Delete 1${T}482${T}906 events?`);
    expect(text('.confirm-text')).toBe(
      'They disappear from search at once and cannot be restored. ' +
      'The disk space returns as 31 files are rewritten — about 6 minutes.');
    expect(text('.confirm-fld > span')).toBe('Type 1482906 to confirm');
    expect(confirmInput().value).toBe('');
    expect(confirmButtons().map(b => clean(b.textContent))).toEqual(['Cancel', 'Delete']);
    expect(confirmButtons()[1].classList.contains('filled')).toBe(true);
    expect(confirmButtons()[1].disabled).toBe(true);

    // Nearly the count is not the count.
    for (const wrong of ['148290', '14829066', '1482905', 'all']) {
      await type(confirmInput(), wrong);
      expect(confirmButtons()[1].disabled).toBe(true);
    }
    one<HTMLFormElement>('.confirm-form')!.dispatchEvent(new Event('submit'));
    await fixture.whenStable();
    http.expectNone(DELETIONS);

    await type(confirmInput(), '1482906');
    expect(confirmButtons()[1].disabled).toBe(false);
    await click(confirmButtons()[1]);

    const sent = http.expectOne(DELETIONS);
    expect(sent.request.method).toBe('POST');
    expect(sent.request.body).toEqual({ preview: 7, events: 1_482_906 });
    // On its way: nothing to press twice, and the dialog stays.
    expect(confirmButtons().map(b => b.disabled)).toEqual([true, true]);
    expect(confirmInput().disabled).toBe(true);
    expect(one('.modal__header .btn-icon')).toBeNull();
    await click(confirmButtons()[1]);
    one<HTMLFormElement>('.confirm-form')!.dispatchEvent(new Event('submit'));
    fixture.componentInstance.closeConfirm();
    await fixture.whenStable();
    http.expectNone(DELETIONS);
    expect(dialog()).not.toBeNull();

    sent.flush(history()[0]);
    await fixture.whenStable();

    // Deleted: the dialog and the preview go, and the History has it.
    expect(dialog()).toBeNull();
    expect(one('.result')).toBeNull();
    expect(deleteButton()).toBeNull();
    expect(filterField().value).toBe(HEALTHZ);
    const list = http.expectOne(DELETIONS);
    expect(list.request.method).toBe('GET');
    list.flush({ deletions: history() });
    await fixture.whenStable();
    expect(rows()[0]).toEqual(['13 Dec 2026 14:31', 'ruslan', HEALTHZ, '11–13 Dec', `1${T}482${T}906`, 'Rewriting files 19 of 31']);

    // The next deletion is asked about as the first was.
    await previewed(board({ preview: 8, events: 3, files: 1 }));
    await click(deleteButton()!);
    expect(confirmInput().disabled).toBe(false);
    expect(confirmButtons().map(b => b.disabled)).toEqual([false, true]);
    await type(confirmInput(), '3');
    await click(confirmButtons()[1]);
    expect(http.expectOne(DELETIONS).request.body).toEqual({ preview: 8, events: 3 });
  });

  it('a history that could not be read is read again once a deletion begins', async () => {
    await mount('fails');
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);
    http.expectOne(DELETIONS).flush(history()[0]);
    await fixture.whenStable();

    // The deletion's own answer is a history of one: it is shown in place of the words.
    expect(one('.history .sublabel.err')).toBeNull();
    expect(rows().map(r => r[5])).toEqual(['Rewriting files 19 of 31']);

    http.expectOne(DELETIONS).flush({ deletions: [deletion(2)] });
    await fixture.whenStable();

    expect(one('.history .sublabel.err')).toBeNull();
    expect(rows().map(r => r[5])).toEqual(['Done']);
  });

  it('shows the deletion a confirmation began at once, whatever the read of the history does', async () => {
    await mount([deletion(2)]);
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);

    http.expectOne(DELETIONS).flush({ ...history()[0], filesDone: 0 });
    await fixture.whenStable();

    // The answer is the deletion's row: it is on the screen before the list is read —
    expect(rows().map(r => r[5])).toEqual(['Rewriting files 0 of 31', 'Done']);
    // — and stays when that read fails.
    http.expectOne(DELETIONS).flush('no', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();
    expect(rows().map(r => r[5])).toEqual(['Rewriting files 0 of 31', 'Done']);
    expect(one('.history .sublabel.err')).toBeNull();

    // It is asked about every three seconds from the confirmation on, until it is done.
    vi.advanceTimersByTime(HISTORY_POLL_MS - 1);
    http.expectNone(DELETIONS);
    vi.advanceTimersByTime(1);
    const done = history();
    done[0] = { ...done[0], filesDone: 31, state: 'done', finishedAt: at(2026, 12, 13, 14, 37) };
    http.expectOne(DELETIONS).flush({ deletions: done });
    await fixture.whenStable();
    expect(rows().map(r => r[5])).toEqual(['Done', 'Done', 'Done']);
    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('a read of the history on its way when a deletion begins is read once more when it has come', async () => {
    const begun = deletion(9, { at: at(2026, 12, 13, 14, 32), filter: HEALTHZ, events: 3, filesTotal: 4, filesDone: 0, state: 'running', finishedAt: null });
    await mount(history());
    await previewed(board({ events: 3 }));
    await click(deleteButton()!);
    await type(confirmInput(), '3');
    vi.advanceTimersByTime(HISTORY_POLL_MS);
    const onItsWay = http.expectOne({ url: DELETIONS, method: 'GET' });

    await click(confirmButtons()[1]);
    http.expectOne({ url: DELETIONS, method: 'POST' }).flush(begun);
    await fixture.whenStable();

    expect(rows().map(r => r[5])).toEqual(['Rewriting files 0 of 4', 'Rewriting files 19 of 31', 'Done', 'Done']);
    http.expectNone(DELETIONS);   // one read at a time

    // Answered before the deletion began, that read does not know of it: the history is asked again at once.
    onItsWay.flush({ deletions: history() });
    await fixture.whenStable();
    http.expectOne(DELETIONS).flush({ deletions: [begun, ...history()] });
    await fixture.whenStable();
    expect(rows().map(r => r[5])).toEqual(['Rewriting files 0 of 4', 'Rewriting files 19 of 31', 'Done', 'Done']);
    http.expectNone(DELETIONS);
  });

  it('lists a deletion once when a read of the history knew of it before its own answer came', async () => {
    const begun = deletion(9, { at: at(2026, 12, 13, 14, 32), filter: HEALTHZ, events: 3, filesTotal: 4, filesDone: 0, state: 'running', finishedAt: null });
    await mount(history());
    await previewed(board({ events: 3 }));
    await click(deleteButton()!);
    await type(confirmInput(), '3');
    await click(confirmButtons()[1]);
    const sent = http.expectOne({ url: DELETIONS, method: 'POST' });

    vi.advanceTimersByTime(HISTORY_POLL_MS);
    http.expectOne({ url: DELETIONS, method: 'GET' }).flush({ deletions: [{ ...begun, filesDone: 1 }, ...history()] });
    await fixture.whenStable();
    sent.flush(begun);
    await fixture.whenStable();

    expect(rows().map(r => r[5])).toEqual(['Rewriting files 0 of 4', 'Rewriting files 19 of 31', 'Done', 'Done']);
    http.expectOne({ url: DELETIONS, method: 'GET' }).flush({ deletions: [{ ...begun, filesDone: 2 }, ...history()] });
    await fixture.whenStable();
    expect(rows().map(r => r[5])).toEqual(['Rewriting files 2 of 4', 'Rewriting files 19 of 31', 'Done', 'Done']);
  });

  it('a confirmation that got no answer may have begun: it says so and reads the history', async () => {
    await mount();
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);

    http.expectOne(DELETIONS).error(new ProgressEvent('error'));
    await fixture.whenStable();

    expect(NO_ANSWER).toBe('The server did not answer. The deletion may have begun: see the history below.');
    expect(dialog()).not.toBeNull();
    expect(text('.confirm-form .error')).toBe(NO_ANSWER);
    expect(confirmButtons().map(b => b.disabled)).toEqual([false, false]);
    // It did begin: the history has it, and is asked about it from now on.
    http.expectOne(DELETIONS).flush({ deletions: history() });
    await fixture.whenStable();
    expect(rows()[0][5]).toBe('Rewriting files 19 of 31');
    vi.advanceTimersByTime(HISTORY_POLL_MS);
    http.expectOne(DELETIONS).flush({ deletions: history() });
    await fixture.whenStable();

    // An answer that is not the server's own — a gateway's page — is no answer either.
    await click(confirmButtons()[1]);
    http.expectOne({ url: DELETIONS, method: 'POST' }).flush('<html>', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();
    expect(text('.confirm-form .error')).toBe(NO_ANSWER);
    http.expectOne({ url: DELETIONS, method: 'GET' }).flush({ deletions: history() });
    await fixture.whenStable();

    // The preview is not known to be gone: it stays when the dialog is closed.
    await click(confirmButtons()[0]);
    expect(one('.result')).not.toBeNull();
  });

  it.each(['a deletion', 'nothing'])('a confirmation answered with %s after the card is closed asks for nothing more', async answer => {
    await mount();
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);
    const sent = http.expectOne(DELETIONS);

    fixture.destroy();

    expect(sent.cancelled).toBe(false);   // it is the server's by now: leaving the page does not take it back
    if (answer === 'a deletion') sent.flush(history()[0]);
    else sent.error(new ProgressEvent('error'));
    vi.advanceTimersByTime(3 * HISTORY_POLL_MS);
    http.expectNone(DELETIONS);
  });

  it('takes the count as it is read: grouped by spaces', async () => {
    await mount();
    await previewed();
    await click(deleteButton()!);

    await type(confirmInput(), ` 1 482${T}906 `);

    expect(confirmButtons()[1].disabled).toBe(false);
  });

  it('Cancel deletes nothing, and the count is typed again the next time', async () => {
    await mount();
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');

    await click(confirmButtons()[0]);

    expect(dialog()).toBeNull();
    expect(one('.result')).not.toBeNull();   // the preview is still the server's
    http.expectNone(DELETIONS);

    await click(deleteButton()!);
    expect(confirmInput().value).toBe('');
    expect(confirmButtons()[1].disabled).toBe(true);

    // The dialog's own close is a Cancel.
    await click(one<HTMLButtonElement>('.modal__header .btn-icon')!);
    expect(dialog()).toBeNull();
  });

  it('shows why a confirmation was refused, in the dialog', async () => {
    await mount();
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);

    http.expectOne(DELETIONS).flush(
      { error: 'The count does not match the preview: 1482907 events.', field: 'events' },
      { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(dialog()).not.toBeNull();
    expect(text('.confirm-form .error')).toBe('The count does not match the preview: 1482907 events.');
    expect(one('.confirm-form .error')!.getAttribute('role')).toBe('alert');
    expect(confirmButtons().map(b => b.disabled)).toEqual([false, false]);
    expect(one('.result')).not.toBeNull();
    http.expectNone(DELETIONS);   // nothing began: the History has nothing new

    // Tried again, the last refusal is not this try's.
    await click(confirmButtons()[1]);
    expect(one('.confirm-form .error')).toBeNull();
    http.expectOne(DELETIONS).flush({ error: 'x' }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();
    expect(text('.confirm-form .error')).toBe('x');
    http.expectNone(DELETIONS);

    // The preview is still the server's: the dialog leaves it, and opened anew says nothing of the last time.
    await click(confirmButtons()[0]);
    expect(one('.result')).not.toBeNull();
    await click(deleteButton()!);
    expect(one('.confirm-form .error')).toBeNull();
  });

  it('a preview the server no longer keeps leaves the screen with the dialog that said so', async () => {
    await mount();
    await previewed();
    await click(deleteButton()!);
    await type(confirmInput(), '1482906');
    await click(confirmButtons()[1]);

    http.expectOne(DELETIONS).flush(
      { error: 'The stored events have changed since the preview. Preview again.' },
      { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();

    // Said in the dialog, over the preview it is about.
    expect(text('.confirm-form .error')).toBe('The stored events have changed since the preview. Preview again.');
    expect(one('.result')).not.toBeNull();
    http.expectNone(DELETIONS);

    await click(confirmButtons()[0]);
    expect(dialog()).toBeNull();
    expect(one('.result')).toBeNull();
    expect(deleteButton()).toBeNull();
    expect(filterField().value).toBe(HEALTHZ);   // the form is as it was: Preview asks again

    // The preview after it is one the server keeps: Cancel leaves it.
    await click(previewButton());
    asked().flush(board({ preview: 8 }));
    await fixture.whenStable();
    await click(deleteButton()!);
    await click(confirmButtons()[0]);
    expect(one('.result')).not.toBeNull();
  });
});

describe('Settings → Retention: the words of the Delete events card', () => {
  it('groups a count in full by thin spaces', () => {
    expect([0, 7, 999, 1000, 12_044_118, 214.4].map(fmtCount)).toEqual(['0', '7', '999', `1${T}000`, `12${T}044${T}118`, '214']);
  });

  it('says about how long the files take', () => {
    expect([0, 1, 59].map(fmtAbout)).toEqual(['less than a minute', 'less than a minute', 'less than a minute']);
    expect([60, 89, 90, 360].map(fmtAbout)).toEqual(['about 1 minute', 'about 1 minute', 'about 2 minutes', 'about 6 minutes']);
    expect([89 * 60, 90 * 60, 5 * 3600, 5.4 * 3600].map(fmtAbout)).toEqual(['about 89 minutes', 'about 2 hours', 'about 5 hours', 'about 5 hours']);
  });

  it('names a range by its days', () => {
    const now = new Date(2026, 11, 13);
    const range = (from: string, to: string, allStored = false) => rangeLabel({ from, to, allStored }, now);

    expect(range(at(2026, 12, 1), at(2026, 12, 2), true)).toBe('all stored');
    expect(range(at(2026, 11, 28, 9), at(2026, 11, 28, 17))).toBe('28 Nov');
    expect(range(at(2026, 11, 27), at(2026, 11, 28, 17, 39))).toBe('27–28 Nov');
    expect(range(at(2026, 11, 27), at(2026, 12, 2))).toBe('27 Nov – 2 Dec');
    expect(range(at(2026, 1, 27), at(2026, 12, 27))).toBe('27 Jan – 27 Dec');
    // A year that is not this one is said.
    expect(range(at(2025, 11, 28, 9), at(2025, 11, 28, 17))).toBe('28 Nov 2025');
    expect(range(at(2025, 11, 27), at(2025, 11, 28))).toBe('27–28 Nov 2025');
    expect(range(at(2025, 11, 27), at(2025, 12, 2))).toBe('27 Nov – 2 Dec 2025');
    expect(range(at(2025, 12, 27), at(2026, 1, 2))).toBe('27 Dec 2025 – 2 Jan 2026');
    expect(range(at(2025, 12, 13), at(2026, 12, 13))).toBe('13 Dec 2025 – 13 Dec 2026');
  });
});

describe('Settings → Retention: who is shown the Delete events card', () => {
  const admin = signal(true);
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        SettingsDirtyService,
        { provide: AuthService, useValue: { isAdmin: admin } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  /** What the tab's other cards ask for. */
  function others(): void {
    http.expectOne('/api/retention').flush({
      verboseDays: 90, debugDays: 3, informationDays: 90, warningDays: 90, errorDays: 90, fatalDays: 90, metricsDays: 30, tracesDays: 14,
    });
    http.expectOne('/api/retention/services').flush({ unreadable: false, services: [] });
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    http.expectOne('/api/storage-limit').flush('no', { status: 500, statusText: 'Server Error' });
  }

  it('an administrator is, under the tab\'s other cards', async () => {
    admin.set(true);
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();
    others();
    http.expectOne(DELETIONS).flush({ deletions: [] });
    http.expectOne('/api/search-history?scope=logs').flush({ pinned: [], recent: [] });
    await f.whenStable();

    const cards = [...(f.nativeElement as HTMLElement).children].map(c => c.tagName.toLowerCase());
    expect(cards).toEqual(['app-section', 'app-service-terms-card', 'app-storage-limit-card', 'app-delete-events-card']);
    expect(TestBed.inject(SettingsDirtyService).dirtyTabsList()).toEqual([]);
    f.destroy();
    http.verify();
  });

  it('nobody else is, and nothing of it is asked of the server', async () => {
    admin.set(false);
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();
    others();
    await f.whenStable();

    expect((f.nativeElement as HTMLElement).querySelector('app-delete-events-card')).toBeNull();
    http.expectNone(DELETIONS);
    http.expectNone(r => r.url.startsWith('/api/search-history'));
    f.destroy();
    http.verify();
  });
});
