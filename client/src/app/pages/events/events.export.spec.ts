import { TestBed } from '@angular/core/testing';
import { NO_ERRORS_SCHEMA, provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { ApiService, ExportedEvents } from '../../core/services/api.service';
import { EventDto } from '../../core/models/event.model';
import { EventsComponent } from './events';
import { EXPORT_MAX, EventsStore } from './store/events.store';
import { EventListRowComponent } from './components/event-list-row/event-list-row';

/** Ticking events and exporting them. */

const row = (id: string, service = 'api'): EventDto =>
  ({ id, '@t': `2026-12-13T14:30:0${id}.1234567+00:00`, '@mt': `m${id}`, '@l': 'Information', '@service': service });
const ROWS = [row('3'), row('2', 'db'), row('1')];

let exported: { events: readonly { id: string; t: string }[]; format: string; out: Subject<ExportedEvents> }[];

const api: Partial<ApiService> = {
  streamEvents: () => of(...ROWS),
  streamLive: () => NEVER,
  aggregate: () => NEVER,
  streamEventCounts: () => NEVER,
  getServiceNames: () => of([]),
  recordSearch: () => of(undefined as void),
  exportEvents: (events, format) => {
    const out = new Subject<ExportedEvents>();
    exported.push({ events, format, out });
    return out;
  },
};

beforeEach(() => { exported = []; });
afterEach(() => {
  TestBed.resetTestingModule();
  vi.restoreAllMocks();
  localStorage.clear();
});

const configure = (): void => {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(), provideRouter([]), EventsStore,
      { provide: ApiService, useValue: api },
      { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
    ],
  });
};

describe('Events store — the selection', () => {
  const loaded = () => {
    configure();
    const store = TestBed.inject(EventsStore);
    store.loadEvents();
    return store;
  };
  const ids = (store: InstanceType<typeof EventsStore>) => [...store.ticked().keys()];

  it('ticks and unticks one event, and keeps its time', () => {
    const store = loaded();
    store.toggleSelection(ROWS[0]);
    expect([...store.ticked()]).toEqual([['3', ROWS[0]['@t']]]);
    store.toggleSelection(ROWS[0]);
    expect(ids(store)).toEqual([]);
  });

  it('selects the rows shown, not the ones a quick search hides', () => {
    const store = loaded();
    store.setQuickSearch('m2');
    store.selectAll();
    expect(ids(store)).toEqual(['2']);
  });

  it('selects no more than an export takes, the first of the list, and lets no other in', () => {
    const many = Array.from({ length: EXPORT_MAX + 5 }, (_, i) => ({ ...row('1'), id: 'e' + i, '@t': new Date(Date.UTC(2026, 11, 13) - i * 1000).toISOString() }));
    vi.spyOn(api, 'streamEvents').mockReturnValue(of(...many));
    const store = loaded();
    store.selectAll();
    expect(ids(store)).toEqual(store.displayedEvents().slice(0, EXPORT_MAX).map(e => e.id));
    expect(ids(store)[0]).toBe('e0');

    store.toggleSelection(many[EXPORT_MAX]);
    expect(store.ticked().has(many[EXPORT_MAX].id)).toBe(false);
    store.toggleSelection(many[3]);                 // one out, and there is room for one
    store.toggleSelection(many[EXPORT_MAX]);
    expect([store.ticked().size, store.ticked().has(many[EXPORT_MAX].id)]).toEqual([EXPORT_MAX, true]);
  });

  it('does not outlive the list it was made in', () => {
    const store = loaded();
    store.selectAll();
    expect(ids(store)).toHaveLength(3);
    store.applyFilter("@l = 'Error'");
    expect(ids(store)).toEqual([]);
  });
});

describe('Events page — exporting', () => {
  const render = async () => {
    configure();
    TestBed.overrideComponent(EventsComponent, { set: { template: '<div #eventsScroll></div>', imports: [] } });
    const fixture = TestBed.createComponent(EventsComponent);
    await fixture.whenStable();
    fixture.componentInstance.store.toggleSelection(ROWS[1]);
    return fixture.componentInstance;
  };

  let name = '';
  beforeEach(() => {
    name = '';
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { name = this.download; });
  });

  it('sends each id with its time and names a JSONL file as one', async () => {
    const page = await render();

    page.exportNow('jsonl');
    expect(exported[0].events).toEqual([{ id: '2', t: ROWS[1]['@t'] }]);
    exported[0].out.next({ blob: new Blob(['{}']), count: 1 });

    expect(name).toMatch(/\.jsonl$/);
    expect(page.store.ticked().size).toBe(0);
    expect(page.exportError()).toBeNull();
  });

  it('says how many events are missing from the file, which is saved all the same', async () => {
    const page = await render();
    page.store.toggleSelection(ROWS[0]);
    page.exportNow('json');
    exported[0].out.next({ blob: new Blob(['[]']), count: 1 });
    expect(name).toMatch(/\.json$/);
    expect(page.exportError()).toBe('Exported 1 of 2 events. The others are no longer stored.');
  });

  it('keeps the ticks made while the export ran', async () => {
    const page = await render();
    page.exportNow('json');
    page.store.toggleSelection(ROWS[0]);
    exported[0].out.next({ blob: new Blob(['[]']), count: 1 });
    expect([...page.store.ticked().keys()]).toEqual(['3']);
  });

  it('says how many are ticked, and that no more can be at the most', async () => {
    const page = await render();
    expect([page.tickedNote(), page.tickedMost()]).toEqual(['1 selected', false]);
    for (let i = 1; i < EXPORT_MAX - 1; i++) page.store.toggleSelection({ ...ROWS[0], id: 'e' + i });
    expect([page.tickedNote(), page.tickedMost()]).toEqual(['1,999 selected', false]);
    page.store.toggleSelection(ROWS[0]);
    expect([page.tickedNote(), page.tickedMost()]).toEqual(['2,000 selected, the most an export takes', true]);
  });

  it('shows that in the bar under the list, which makes room for it', async () => {
    configure();
    TestBed.overrideComponent(EventsComponent, { set: { imports: [], schemas: [NO_ERRORS_SCHEMA] } });   // the page's own template, its parts left out
    const fixture = TestBed.createComponent(EventsComponent);
    await fixture.whenStable();
    const { store } = fixture.componentInstance;
    const bar = async () => {
      await fixture.whenStable();
      const el = fixture.nativeElement.querySelector('.events-footer') as HTMLElement;
      return [el.querySelector('.ev-footer-ticked')?.textContent, el.classList.contains('has-ticks'), el.classList.contains('ticked-most')];
    };

    expect(await bar()).toEqual([undefined, false, false]);
    for (let i = 1; i < EXPORT_MAX; i++) store.toggleSelection({ ...ROWS[0], id: 'e' + i });
    expect(await bar()).toEqual(['1,999 selected', true, false]);
    store.toggleSelection(ROWS[0]);
    expect(await bar()).toEqual(['2,000 selected, the most an export takes', true, true]);
  });

  it('says why an export failed and keeps the selection', async () => {
    const page = await render();
    page.exportNow('csv');
    exported[0].out.error(new Error('Too many searches are running.'));
    expect(page.exportError()).toBe('Too many searches are running.');
    expect(page.exporting()).toBe(false);
    expect(page.store.ticked().size).toBe(1);
  });
});

describe('Event list row — the checkbox', () => {
  const render = async (selectable?: boolean) => {
    configure();
    const fixture = TestBed.createComponent(EventListRowComponent);
    fixture.componentRef.setInput('event', ROWS[0]);
    if (selectable !== undefined) fixture.componentRef.setInput('selectable', selectable);
    await fixture.whenStable();
    return fixture;
  };

  it('is not there unless the parent asks for it', async () => {
    const fixture = await render();
    expect(fixture.nativeElement.querySelector('.ev-tick')).toBeNull();
  });

  it('sits in the row\'s own line, and a click on it does not open the row', async () => {
    const fixture = await render(true);
    const toggled = vi.fn(), opened = vi.fn();
    fixture.componentInstance.toggled.subscribe(toggled);
    fixture.componentInstance.selectRequested.subscribe(opened);
    fixture.nativeElement.querySelector('.ev-main > .ev-tick').click();
    expect(toggled).toHaveBeenCalledTimes(1);
    expect(opened).not.toHaveBeenCalled();
  });

  it('is ticked when the list has the event ticked, and not for the click alone', async () => {
    const fixture = await render(true);
    const box = fixture.nativeElement.querySelector('.ev-tick') as HTMLInputElement;
    box.click();
    await fixture.whenStable();
    expect(box.checked).toBe(false);
    const done = fixture.componentInstance.toggled.subscribe(() => fixture.componentRef.setInput('ticked', !fixture.componentInstance.ticked()));
    for (const on of [true, false, true]) {
      box.click();
      await fixture.whenStable();
      expect(box.checked).toBe(on);
    }
    done.unsubscribe();
  });
});

describe('ApiService — an export', () => {
  it('counts the events by the server\'s word', () => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    const counts: number[] = [];
    const ask = () => {
      TestBed.inject(ApiService).exportEvents([{ id: '1', t: 't' }, { id: '2', t: 't' }], 'csv').subscribe(e => counts.push(e.count));
      return TestBed.inject(HttpTestingController).expectOne('/api/events/export');
    };
    ask().flush(new Blob([]), { headers: { 'X-Ameto-Exported': '1' } });
    ask().flush(new Blob([]));
    expect(counts).toEqual([1, 2]);
  });

  it('fails with the server\'s own sentence, read out of the blob', async () => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    const failed = new Promise<Error>(resolve =>
      TestBed.inject(ApiService).exportEvents([{ id: '1', t: 't' }], 'csv').subscribe({ error: resolve }));
    const req = TestBed.inject(HttpTestingController).expectOne('/api/events/export');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ events: [{ id: '1', t: 't' }], format: 'csv' });
    const refusal = '{"error":"An export takes at most 2000 events."}';
    // jsdom's Blob cannot be read: it has no text().
    req.flush(Object.assign(new Blob([refusal]), { text: () => Promise.resolve(refusal) }), { status: 400, statusText: 'Bad Request' });
    expect((await failed).message).toBe('An export takes at most 2000 events.');
  });
});
