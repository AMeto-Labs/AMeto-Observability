import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { EventDto } from '../../core/models/event.model';
import { EventsComponent } from './events';
import { EventsStore } from './store/events.store';
import { EventListRowComponent } from './components/event-list-row/event-list-row';

/** Ticking events and exporting them. */

const row = (id: string, service = 'api'): EventDto =>
  ({ id, '@t': `2026-12-13T14:30:0${id}.1234567+00:00`, '@mt': `m${id}`, '@l': 'Information', '@service': service });
const ROWS = [row('3'), row('2', 'db'), row('1')];

let exported: { events: readonly { id: string; t: string }[]; format: string; out: Subject<Blob> }[];

const api: Partial<ApiService> = {
  streamEvents: () => of(...ROWS),
  streamLive: () => NEVER,
  aggregate: () => NEVER,
  streamEventCounts: () => NEVER,
  getServiceNames: () => of([]),
  recordSearch: () => of(undefined as void),
  exportEvents: (events, format) => {
    const out = new Subject<Blob>();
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

  it('sends each id with its time and names a JSONL file as one', async () => {
    const page = await render();
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    let name = '';
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { name = this.download; });

    page.exportNow('jsonl');
    expect(exported[0].events).toEqual([{ id: '2', t: ROWS[1]['@t'] }]);
    exported[0].out.next(new Blob(['{}']));

    expect(name).toMatch(/\.jsonl$/);
    expect(page.store.ticked().size).toBe(0);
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
});

describe('ApiService — a refused export', () => {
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
