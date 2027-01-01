import { TestBed } from '@angular/core/testing';
import { EventsComponent } from './events';
import { provideRouter, Router } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, Eye } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiService } from '../../core/services/api.service';
import { EventsStore } from './store/events.store';
import { COLUMN_KEY, WIDTH_KEY, loadWidths, DEFAULT_COLUMNS, columnLayout, columnValue, loadColumns, CELL_TEXT_MAX } from './store/event-columns';
import { EventColumnsComponent } from './components/event-columns/event-columns';
import { EventListRowComponent } from './components/event-list-row/event-list-row';

const event = {
  id: '123', '@t': '2026-12-30T00:00:00Z', '@l': 'Information', '@mt': 'Example', '@tr': 'trace-1',
  props: { Message: { PaymentId: 0 }, Items: [{ done: false }], 'a,b': null },
};

async function open(url = '/') {
  const api: Partial<ApiService> = {
    streamEvents: () => of(event), streamLive: () => NEVER, aggregate: () => NEVER,
    streamEventCounts: () => NEVER, getServiceNames: () => of([]), recordSearch: () => of(undefined),
  };
  TestBed.configureTestingModule({ providers: [
    provideRouter([]), EventsStore, { provide: ApiService, useValue: api },
    { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ Eye }) },
  ] });
  const router = TestBed.inject(Router);
  await router.navigateByUrl(url);
  const store = TestBed.inject(EventsStore);
  store.initFromUrl();
  return { store, router };
}

afterEach(() => {
  TestBed.resetTestingModule();
  localStorage.removeItem(COLUMN_KEY);
  localStorage.removeItem(WIDTH_KEY);
});

describe('Event columns', () => {
  it('hides Service by default and remembers it when enabled through the picker', async () => {
    const { store } = await open();
    expect(store.columns()).toEqual(['time', 'level', 'message']);
    const picker = TestBed.createComponent(EventColumnsComponent).componentInstance;
    expect(picker.visibleFields().some(field => field.id === 'service')).toBe(true);
    picker.toggle('service');
    expect(loadColumns(null)).toEqual(['time', 'level', 'service', 'message']);
    expect(columnLayout(store.columns()).extra).toEqual([]);
  });

  it('previews a drag, ignores other pointers and commits once on release', async () => {
    TestBed.overrideComponent(EventsComponent, {
      set: { template: '<div #eventsScroll></div>', imports: [] },
    });
    await open();
    const fixture = TestBed.createComponent(EventsComponent);
    await fixture.whenStable();
    const page = fixture.componentInstance;
    page.store.setColumns(['time', 'level', 'service', 'message']);
    const save = vi.spyOn(page.store, 'setColumnWidth');
    const cell = { offsetWidth: 120 } as HTMLElement;
    const pointer = (clientX: number, pointerId = 1) => ({
      button: 0, isPrimary: true, pointerId, clientX, preventDefault: vi.fn(),
      currentTarget: { setPointerCapture: vi.fn() },
    }) as unknown as PointerEvent;
    page.beginColumnResize(pointer(50), 'service', cell);
    page.resizeColumn(pointer(80));
    page.resizeColumn(pointer(100, 2), true);
    expect(Object.values(page.sizing().styles)).toContain('0 0 150px');
    expect(save).not.toHaveBeenCalled();
    page.resizeColumn(pointer(80), true);
    expect(save).toHaveBeenCalledTimes(1);
    expect(page.store.columnWidths()['service']).toBe(150);
    const pickerKey = page.columns().ordered.at(-1)!.headerKey;
    page.store.setColumns(['message', 'service']);
    expect(page.columns().ordered.at(-1)!.headerKey).toBe(pickerKey);
    expect(page.sizing().styles['--ev-flex-1']).toBe('1 1 0px');
    page.store.setColumns(['service', 'message']);
    expect(page.sizing().styles['--ev-flex-0']).toBe('0 0 150px');
    await fixture.whenStable();
  });

  it('prefers a shared layout and preserves it across filter changes', async () => {
    localStorage.setItem(COLUMN_KEY, '["time"]');
    const ids = ['message', "prop:@Properties['a,b']"];
    const { store, router } = await open('/?cols=' + encodeURIComponent(JSON.stringify(ids)));
    expect(store.columns()).toEqual(ids);
    store.applyFilter('test');
    store.syncUrl();
    await vi.waitFor(() => expect(router.parseUrl(router.url).queryParamMap.get('cols')).toBe(JSON.stringify(ids)));
    expect(loadColumns(null)).toEqual(['time']);
  });

  it('opens the eye picker, toggles a property, remembers it and resets', async () => {
    localStorage.setItem(COLUMN_KEY, '["time"]');
    const { store, router } = await open();
    expect(store.columns()).toEqual(['time']);
    const fixture = TestBed.createComponent(EventColumnsComponent);
    await fixture.whenStable();
    fixture.nativeElement.querySelector('button').click();
    await fixture.whenStable();
    const box = document.querySelector<HTMLInputElement>('label[title="Message.PaymentId"] input');
    expect(box).toBeTruthy();
    box!.click();
    await fixture.whenStable();
    const ids = ['time', 'prop:Message.PaymentId'];
    expect(store.columns()).toEqual(ids);
    expect(loadColumns(null)).toEqual(ids);
    await vi.waitFor(() => expect(router.parseUrl(router.url).queryParamMap.get('cols')).toBe(JSON.stringify(ids)));
    document.querySelector<HTMLButtonElement>('button[aria-label="Move Message.PaymentId up"]')!.click();
    await fixture.whenStable();
    const reordered = ['prop:Message.PaymentId', 'time'];
    expect(loadColumns(null)).toEqual(reordered);
    await vi.waitFor(() => expect(router.parseUrl(router.url).queryParamMap.get('cols')).toBe(JSON.stringify(reordered)));
    document.querySelector<HTMLButtonElement>('section[aria-label="Columns"] header button')!.click();
    await fixture.whenStable();
    expect(loadColumns(null)).toEqual(DEFAULT_COLUMNS);
    expect(store.columns()).toEqual(DEFAULT_COLUMNS);
  });

  it('renders selected values without losing zero, false, null or missing cells', async () => {
    await open();
    const layout = columnLayout(['trace', 'prop:Message.PaymentId', 'prop:Items[0].done', "prop:@Properties['a,b']", 'prop:missing']);
    expect(layout.extra.map(col => columnValue(event, col))).toEqual(['trace-1', 0, false, 'null', '']);
    const fixture = TestBed.createComponent(EventListRowComponent);
    fixture.componentRef.setInput('event', event);
    fixture.componentRef.setInput('columns', layout);
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('.ev-msg, .ev-ts, .ev-level, .ev-svc')).toBeNull();
    expect(fixture.nativeElement.querySelectorAll('.ev-field')).toHaveLength(5);
    expect(fixture.nativeElement.querySelector('.ev-number').textContent).toBe('0');
    expect(fixture.nativeElement.querySelector('.ev-bool').textContent).toBe('false');
    fixture.componentRef.setInput('columns', columnLayout(['message', 'trace', 'level', 'time']));
    await fixture.whenStable();
    const cells: HTMLCollection = fixture.nativeElement.querySelector('.ev-meta').children;
    expect(Array.from(cells, el => el.className)).toEqual(['ev-msg', 'ev-field', 'ev-level', 'ev-ts']);
  });

  it('keeps widths by field identity across reordering and resets one independently', async () => {
    const { store, router } = await open();
    store.setColumns(['time', 'prop:Message.PaymentId', 'message']);
    store.setColumnWidth('prop:Message.PaymentId', 213);
    store.setColumnWidth('time', 1);
    store.setColumns(['prop:Message.PaymentId', 'time', 'message']);
    expect(loadWidths(null)).toEqual({ 'prop:Message.PaymentId': 213, time: 88 });
    await vi.waitFor(() => expect(router.parseUrl(router.url).queryParamMap.get('widths'))
      .toBe(JSON.stringify(store.columnWidths())));
    store.setColumnWidth('time', null);
    expect(loadWidths(null)).toEqual({ 'prop:Message.PaymentId': 213 });
  });

  it('restores widths from links ahead of saved preferences and rejects malformed sizes', async () => {
    localStorage.setItem(WIDTH_KEY, '{"trace":220}');
    const { store } = await open('/?widths=' + encodeURIComponent('{"service":190,"trace":"10px","message":-5}'));
    expect(store.columnWidths()).toEqual({ service: 190 });
    expect(loadWidths('invalid')).toEqual({});
  });

  it('saves of a shared link only the width that was changed', async () => {
    localStorage.setItem(COLUMN_KEY, '["time","message"]');
    localStorage.setItem(WIDTH_KEY, '{"trace":220,"time":130}');
    const { store } = await open('/?cols=' + encodeURIComponent('["time","service","trace","message"]') + '&widths=' + encodeURIComponent('{"service":190,"trace":300}'));
    store.setColumnWidth('time', 140);
    expect(store.columnWidths()).toEqual({ service: 190, trace: 300, time: 140 });
    expect([loadColumns(null), loadWidths(null)]).toEqual([['time', 'message'], { trace: 220, time: 140 }]);
    store.setColumnWidth('trace', null);
    expect([loadColumns(null), loadWidths(null)]).toEqual([['time', 'message'], { time: 140 }]);
  });

  it('scrolls the rows with a header that a focused grip scrolled, and only then', async () => {
    TestBed.overrideComponent(EventsComponent, { set: { template: '<div #columnHeader></div><div #eventsScroll></div>', imports: [] } });
    await open();
    const fixture = TestBed.createComponent(EventsComponent);
    await fixture.whenStable();
    const [header, list] = fixture.nativeElement.querySelectorAll('div') as NodeListOf<HTMLElement>;
    const page = fixture.componentInstance;
    header.scrollLeft = 80;
    page.onHeaderScroll({ target: header } as unknown as Event);
    expect(list.scrollLeft).toBe(80);
    page.onEventsScroll({ target: list } as unknown as Event);
    expect(header.scrollLeft).toBe(80);

    // The list's own scroll moves the header, whose event comes when the list is further already.
    list.scrollLeft = 200;
    page.onEventsScroll({ target: list } as unknown as Event);
    list.scrollLeft = 260;
    page.onHeaderScroll({ target: header } as unknown as Event);
    expect([header.scrollLeft, list.scrollLeft]).toEqual([200, 260]);

    // Another header, as after a look at the groups, is where the list never put it.
    const another = document.createElement('div');
    another.scrollLeft = 200;
    page.onHeaderScroll({ target: another } as unknown as Event);
    expect(list.scrollLeft).toBe(200);
  });

  it('shows as much of a long value as a cell can use', () => {
    const [column] = columnLayout(['prop:Body']).extra;
    const text = (length: number) => columnValue({ ...event, props: { Body: 'x'.repeat(length) } }, column);
    expect(text(CELL_TEXT_MAX)).toBe('x'.repeat(CELL_TEXT_MAX));
    expect(text(CELL_TEXT_MAX + 1)).toBe('x'.repeat(CELL_TEXT_MAX) + '…');
  });

  it('cuts a long value between two characters, not inside of one', () => {
    const [column] = columnLayout(['prop:Body']).extra;
    const text = (before: number) => columnValue({ ...event, props: { Body: 'x'.repeat(before) + '😀 and more' } }, column);
    expect(text(CELL_TEXT_MAX - 1)).toBe('x'.repeat(CELL_TEXT_MAX - 1) + '…');
    expect(text(CELL_TEXT_MAX - 2)).toBe('x'.repeat(CELL_TEXT_MAX - 2) + '😀…');
    expect(text(CELL_TEXT_MAX)).toBe('x'.repeat(CELL_TEXT_MAX) + '…');
  });

  it('reads the levels of an old link only where its filter has none, however it says them', async () => {
    for (const [filter, says] of [
      ['@l <> \'Debug\'', null], ['@l != \'Debug\'', null], ['@l not in [\'Debug\']', null], ['@l in [\'Error\']', null], ['@l=\'Error\'', null],
      ['@service = \'a\'', '@l = \'Error\' and @service = \'a\''],
    ] as const) {
      const { store } = await open('/?levels=Error&filter=' + encodeURIComponent(filter));
      expect(store.filter()).toBe(says ?? filter);
      TestBed.resetTestingModule();
    }
  });

  it('ignores invalid or duplicate entries and never hides every column', () => {
    expect(loadColumns('not json')).toEqual(DEFAULT_COLUMNS);
    expect(loadColumns('["unknown",false]')).toEqual(DEFAULT_COLUMNS);
    expect(loadColumns('["level","level","message"]')).toEqual(['level', 'message']);
  });
});
