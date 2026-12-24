import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach, onTestFinished, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { AggregationDto, EventDto } from '../../core/models/event.model';
import { PropertyMenuComponent } from '../../shared/components/property-menu/property-menu';
import { EventDetailComponent } from './components/event-detail/event-detail';
import { EventsTopValuesComponent } from './components/events-top-values/events-top-values';
import { EventsStore } from './store/events.store';

/**
 * "Top values" of a property (design canvas, page `logs-next`: "LogsNext-top-values" and the
 * sheet of "LogsNext-groups-phone"): what is asked of the server, the view that draws the answer,
 * what its buttons give the page, and the ways in — the property menu, the Service menu and the
 * phone's action sheet.
 */

/** A count as the page writes it: grouped by a thin space. */
const n = (text: string) => text.replace(/ (?=\d{3})/g, '\u202F');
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

interface AggCall { q: { filter: string; from?: string; to?: string }; out: Subject<AggregationDto> }
let calls: AggCall[];

const api: Partial<ApiService> = {
  aggregate: ((q: AggCall['q']) => {
    const out = new Subject<AggregationDto>();
    calls.push({ q, out });
    return out;
  }) as ApiService['aggregate'],
  getTrace: () => NEVER,
  getServiceNames: () => of([]),
};

/** The board's numbers: fourteen providers, and the events that name none. */
const BOARD: [string | null, number][] = [
  ['halyk', 1961], ['kaspi', 1294], ['visa-direct', 566], ['forte', 370], ['jusan', 162], ['bcc', 85],
  ['freedom', 39], ['eurasian', 21], ['rbk', 14], ['altyn', 9], ['nurbank', 3], ['otbasy', 2], ['home', 2], ['zaman', 1],
  [null, 7902],
];

function answer(rows: [string | null, number][] = BOARD, more: Partial<AggregationDto> = {}): AggregationDto {
  return {
    from: '2026-12-12T09:30:00.0000000Z', to: '2026-12-13T09:30:00.0000000Z',
    keyColumns: ['Provider'], valueColumns: ['count'],
    rows: rows.map(([key, count]) => ({ key: [key], values: [count] })),
    scanned: 12431, groupsFound: rows.length, partial: false, ...more,
  };
}

const FROM = '2026-12-12T09:30:00.000Z';
const RANGE = () => ({ from: FROM, to: undefined });
const FILTER = "@l = 'Information'";
const QUERY = "select count(*) where @l = 'Information' group by Provider";

const EVENT: EventDto = {
  id: '7', '@t': '2026-12-13T06:42:07.3180000Z', '@l': 'Information', '@service': 'payments-api',
  '@mt': 'Payment {PaymentId} authorized: {Amount} {Currency} via {Provider}, elapsed {Elapsed} ms',
  props: { PaymentId: 'pay_7Rm4', Amount: 1250, Currency: 'KZT', Provider: 'halyk', Elapsed: 318, Buyer: { Id: 5 } },
} as EventDto;

function providers(): unknown[] {
  return [
    provideZonelessChangeDetection(),
    provideRouter([]),
    { provide: ApiService, useValue: api },
    { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
  ];
}

async function settle(fixture: ComponentFixture<unknown>): Promise<void> {
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
}

beforeEach(() => {
  calls = [];
  localStorage.clear();
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.restoreAllMocks();
  document.querySelectorAll('.cdk-overlay-container').forEach(c => c.remove());
});

describe('Top values — the view', () => {
  let fixture: ComponentFixture<EventsTopValuesComponent>;
  let el: HTMLElement;
  let picked: string[];
  let backs: number;

  async function view(inputs: Record<string, unknown> = {}): Promise<void> {
    TestBed.configureTestingModule({ providers: providers() as [] });
    fixture = TestBed.createComponent(EventsTopValuesComponent);
    fixture.componentRef.setInput('target', { path: 'Provider', label: 'Provider' });
    fixture.componentRef.setInput('filter', FILTER);
    fixture.componentRef.setInput('range', RANGE);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    picked = [];
    backs = 0;
    fixture.componentInstance.filterSelected.subscribe(f => picked.push(f));
    fixture.componentInstance.back.subscribe(() => backs++);
    el = fixture.nativeElement;
    await settle(fixture);
  }

  async function answered(dto = answer(), inputs: Record<string, unknown> = {}): Promise<void> {
    await view(inputs);
    calls[calls.length - 1].out.next(dto);
    await settle(fixture);
  }

  const rows = () => Array.from(el.querySelectorAll('.tv-row'));
  const cells = (r: Element) => ['.tv-value', '.tv-count', '.tv-share'].map(c => text(r.querySelector(c)));

  it('asks the page\u2019s own aggregation: the filter\u2019s events counted by the property, over the page\u2019s range', async () => {
    await view();

    expect(calls).toHaveLength(1);
    expect(calls[0].q).toEqual({ filter: QUERY, from: FROM, to: undefined });
    expect(text(el.querySelector('.tv-title'))).toBe('Top values of Provider');
    expect(text(el.querySelector('[role=status]'))).toBe('Counting\u2026');
    expect(rows()).toHaveLength(0);
    expect(el.querySelector<HTMLButtonElement>('.tv-copy')!.disabled).toBe(true);
  });

  it('asks without a where when the page has no filter', async () => {
    await view({ filter: '' });
    expect(calls[0].q.filter).toBe('select count(*) group by Provider');
  });

  it('draws the board: ten values with their count, share and bar, then the folded and the absent', async () => {
    await answered();

    expect(text(el.querySelector('.tv-scope'))).toBe(n('in 12 431 events of the current filter and range'));
    expect(rows().map(cells)).toEqual([
      ['halyk', n('1 961'), '15.8 %'], ['kaspi', n('1 294'), '10.4 %'], ['visa-direct', '566', '4.6 %'],
      ['forte', '370', '3.0 %'], ['jusan', '162', '1.3 %'], ['bcc', '85', '0.7 %'], ['freedom', '39', '0.3 %'],
      ['eurasian', '21', '0.2 %'], ['rbk', '14', '0.1 %'], ['altyn', '9', '0.1 %'],
      ['4 other values', '8', '0.1 %'], ['no such property', n('7 902'), '63.6 %'],
    ]);
    // The bars are scaled to the largest value.
    expect(rows().slice(0, 3).map(r => r.querySelector<HTMLElement>('.tv-bar i')!.style.width)).toEqual(['100%', '66%', '28.9%']);
    // The two muted rows: no bar, no buttons.
    for (const r of rows().slice(10)) {
      expect(r.classList.contains('muted')).toBe(true);
      expect(r.querySelector('.tv-bar i')).toBeNull();
      expect(r.querySelectorAll('button')).toHaveLength(0);
    }
    expect(rows().slice(0, 10).every(r => !r.classList.contains('muted'))).toBe(true);

    const foot = el.querySelector('.tv-foot')!;
    expect(text(foot.children[0])).toBe('14 distinct values');
    expect(text(foot.querySelector('.tv-link'))).toBe('Open as table');
    expect(text(foot.querySelector('.tv-runs'))).toBe('runs select count(*) \u2026 group by Provider');
    expect(el.querySelector('[role=status]')).toBeNull();
  });

  it('gives each value "=" and "\u2260", which add it to the page\u2019s filter', async () => {
    await answered();
    const buttons = Array.from(rows()[1].querySelectorAll<HTMLButtonElement>('.tv-eq'));

    expect(buttons.map(b => [text(b), b.getAttribute('aria-label')])).toEqual([['=', 'Only this value'], ['\u2260', 'Exclude this value']]);
    buttons[0].click();
    buttons[1].click();
    expect(picked).toEqual(["(@l = 'Information') and Provider = 'kaspi'", "(@l = 'Information') and Provider <> 'kaspi'"]);
  });

  it('gives the condition alone when the page has no filter, and a number as a number', async () => {
    await answered(answer([['318', 4], ['007', 1]]), { filter: '', target: { path: 'Elapsed', label: 'Elapsed' } });

    rows()[0].querySelector<HTMLButtonElement>('.tv-eq')!.click();
    rows()[1].querySelector<HTMLButtonElement>('.tv-eq')!.click();
    expect(picked).toEqual(['Elapsed = 318', "Elapsed = '007'"]);
  });

  it('"Open as table" gives the page the query it ran', async () => {
    await answered();
    el.querySelector<HTMLButtonElement>('.tv-link')!.click();
    expect(picked).toEqual([QUERY]);
  });

  it('"Overview" asks the drawer for the overview back', async () => {
    await answered();
    const back = el.querySelector<HTMLButtonElement>('.tv-back')!;
    expect(text(back)).toBe('Overview');
    back.click();
    expect(backs).toBe(1);
  });

  it('copies the rows as a table', async () => {
    const writeText = clipboardForThisTest();
    await answered(answer([['halyk', 3], [null, 1]]));
    const copy = el.querySelector<HTMLButtonElement>('.tv-copy')!;
    expect(copy.getAttribute('aria-label')).toBe('Copy as table');
    expect(copy.disabled).toBe(false);

    await fixture.componentInstance.copyTable();

    expect(writeText).toHaveBeenCalledWith('Provider\tEvents\tShare\nhalyk\t3\t75.0 %\nno such property\t1\t25.0 %');
    expect(fixture.componentInstance.copied()).toBe(true);
  });

  it('says so when nothing matches', async () => {
    await answered(answer([]));

    expect(text(el.querySelector('.tv-scope'))).toBe('in 0 events of the current filter and range');
    expect(text(el.querySelector('.tv-empty'))).toBe('No events match the current filter');
    expect(rows()).toHaveLength(0);
    expect(el.querySelector('.tv-foot')).toBeNull();
  });

  it('says why when the count is not whole', async () => {
    await answered(answer(BOARD, { partial: true, partialReason: 'The scan stopped at 2,000,000 events.' }));

    expect(text(el.querySelector('.tv-partial'))).toBe('The scan stopped at 2,000,000 events.');
    expect(rows()).toHaveLength(12);
  });

  it('shows the server\u2019s sentence when the count failed, and asks again on Retry', async () => {
    await view();
    calls[0].out.error({ error: { error: ' The server is busy. Try again in a moment. ' } });
    await settle(fixture);

    expect(text(el.querySelector('[role=alert] span'))).toBe('The server is busy. Try again in a moment.');
    expect(rows()).toHaveLength(0);

    el.querySelector<HTMLButtonElement>('.tv-retry')!.click();
    await settle(fixture);
    expect(calls).toHaveLength(2);
    expect(calls[1].q).toEqual(calls[0].q);
    expect(el.querySelector('[role=alert]')).toBeNull();

    calls[1].out.error({});
    await settle(fixture);
    expect(text(el.querySelector('[role=alert] span'))).toBe('The values could not be counted.');
  });

  it('asks again when the filter or the property changes, and drops the answer to the question before', async () => {
    await view();
    const first = calls[0].out;

    fixture.componentRef.setInput('filter', "(@l = 'Information') and Provider = 'kaspi'");
    await settle(fixture);
    expect(calls).toHaveLength(2);
    expect(calls[1].q.filter).toBe("select count(*) where (@l = 'Information') and Provider = 'kaspi' group by Provider");
    expect(first.observed).toBe(false);

    first.next(answer());                       // too late: not this question's
    await settle(fixture);
    expect(rows()).toHaveLength(0);

    calls[1].out.next(answer([['kaspi', 1294]]));
    await settle(fixture);
    expect(rows().map(cells)).toEqual([['kaspi', n('1 294'), '100.0 %']]);

    fixture.componentRef.setInput('target', { path: 'Currency', label: 'Currency' });
    await settle(fixture);
    expect(calls).toHaveLength(3);
    expect(calls[2].q.filter).toMatch(/group by Currency$/);
    expect(rows()).toHaveLength(0);              // the rows of another property are not this one's
    expect(el.querySelector<HTMLButtonElement>('.tv-copy')!.disabled).toBe(true);   // nor are they there to copy
    expect(text(el.querySelector('.tv-title'))).toBe('Top values of Currency');
  });

  it('reads the range when it asks: a preset\u2019s ends move with the clock', async () => {
    let from = FROM;
    await view({ range: () => ({ from, to: undefined }) });
    from = '2026-12-12T09:31:00.000Z';

    calls[0].out.error({});
    await settle(fixture);
    el.querySelector<HTMLButtonElement>('.tv-retry')!.click();
    await settle(fixture);

    expect(calls.map(c => c.q.from)).toEqual([FROM, '2026-12-12T09:31:00.000Z']);
  });

  it('names the events without a service as that', async () => {
    await answered(answer([['payments-api', 3], [null, 1]]), { target: { path: '@service', label: 'Service' } });

    expect(calls[0].q.filter).toBe("select count(*) where @l = 'Information' group by @service");
    expect(text(el.querySelector('.tv-title'))).toBe('Top values of Service');
    expect(rows().map(r => cells(r)[0])).toEqual(['payments-api', 'no service']);
  });

  it('does not ask a table for its events', async () => {
    await view({ filter: 'select count(*) group by @l' });

    expect(calls).toHaveLength(0);
    expect(text(el.querySelector('[role=alert] span'))).toBe('A table has no events to count.');
  });

  describe('as the phone\u2019s sheet', () => {
    const sheetRows = () => Array.from(el.querySelectorAll('.tvs-row'));

    it('has six values and the two muted rows, taller and without the row buttons', async () => {
      await answered(answer(), { sheet: true });

      expect(fixture.nativeElement.classList.contains('tv--sheet')).toBe(true);
      expect(text(el.querySelector('h2.tvs-title'))).toBe('Top values of Provider');
      expect(text(el.querySelector('.tv-scope'))).toBe(n('in 12 431 events of the current filter and range'));
      expect(sheetRows().map(r => ['.tvs-value', '.tvs-count', '.tvs-share'].map(c => text(r.querySelector(c))))).toEqual([
        ['halyk', n('1 961'), '15.8 %'], ['kaspi', n('1 294'), '10.4 %'], ['visa-direct', '566', '4.6 %'],
        ['forte', '370', '3.0 %'], ['jusan', '162', '1.3 %'], ['bcc', '85', '0.7 %'],
        ['8 other values', '91', '0.7 %'], ['no such property', n('7 902'), '63.6 %'],
      ]);
      expect(sheetRows().map(r => r.querySelector('.tvs-bar') !== null)).toEqual([true, true, true, true, true, true, false, false]);
      expect(el.querySelectorAll('.tv-row, .tv-eq, .tv-head, .tv-foot')).toHaveLength(0);
    });

    it('opens the table from its one button, and closes by its cross', async () => {
      await answered(answer(), { sheet: true });

      const open = el.querySelector<HTMLButtonElement>('.tvs-open')!;
      expect(text(open)).toBe('Open as table');
      open.click();
      expect(picked).toEqual([QUERY]);

      const close = el.querySelector<HTMLButtonElement>('.tvs-close')!;
      expect(close.getAttribute('aria-label')).toBe('Close');
      close.click();
      expect(backs).toBe(1);
    });
  });
});

describe('Top values — the property menu', () => {
  async function menu(inputs: Record<string, unknown>): Promise<ComponentFixture<PropertyMenuComponent>> {
    TestBed.configureTestingModule({ providers: providers() as [] });
    const fixture = TestBed.createComponent(PropertyMenuComponent);
    fixture.componentRef.setInput('propKey', 'Provider');
    fixture.componentRef.setInput('floating', false);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    await settle(fixture);
    return fixture;
  }
  const open = (f: ComponentFixture<PropertyMenuComponent>) => {
    const groups = Array.from((f.nativeElement as HTMLElement).querySelectorAll('.pm-group'));
    const group = groups.find(g => text(g.querySelector('.pm-section')) === 'Open');
    return group ? Array.from(group.querySelectorAll('.pm-item')).map(text) : null;
  };

  it('has "Top values" first in Open, and asks the host for it', async () => {
    const fixture = await menu({ topValues: true, viewable: true, crossLabel: 'Find in traces' });
    expect(open(fixture)).toEqual(['Top values', 'Full value', 'Find in traces']);

    let asked = 0;
    fixture.componentInstance.topValuesRequested.subscribe(() => asked++);
    const item = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.pm-item--accent')!;
    expect(text(item)).toBe('Top values');
    item.click();
    expect(asked).toBe(1);
  });

  it('opens the group for that item alone', async () => {
    expect(open(await menu({ topValues: true }))).toEqual(['Top values']);
  });

  it('is as it was for a host that does not offer it', async () => {
    expect(open(await menu({ viewable: true, crossLabel: 'Find in logs' }))).toEqual(['Full value', 'Find in logs']);
    TestBed.resetTestingModule();
    expect(open(await menu({}))).toBeNull();
  });
});

describe('Top values — the ways in from the event', () => {
  let fixture: ComponentFixture<EventDetailComponent>;
  let el: HTMLElement;
  let picked: string[];

  async function detail(inputs: Record<string, unknown> = {}): Promise<EventDetailComponent> {
    TestBed.configureTestingModule({ providers: providers() as [] });
    fixture = TestBed.createComponent(EventDetailComponent);
    fixture.componentRef.setInput('event', EVENT);
    fixture.componentRef.setInput('currentFilter', FILTER);
    fixture.componentRef.setInput('topValuesRange', RANGE);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    picked = [];
    fixture.componentInstance.filterSelected.subscribe(f => picked.push(f));
    el = fixture.nativeElement;
    await settle(fixture);
    return fixture.componentInstance;
  }

  const prop = (c: EventDetailComponent, label: string) => c.allProps().find(p => p.label === label)!;
  const ctxItems = () => Array.from(document.querySelectorAll('.ctx-menu button')).map(text);
  const sheetItems = () => Array.from(document.querySelectorAll('.bs-act .bs-act-a')).map(text);

  it('the Service menu has it between "Exclude this service" and "Copy name", in a group of its own', async () => {
    const c = await detail({ touch: true });       // the menu as a sheet: in the page, not an overlay
    c.menuType.set('service');
    await settle(fixture);

    expect(ctxItems()).toEqual(['Only this service', 'Exclude this service', 'Top values', 'Copy name']);
    const item = Array.from(document.querySelectorAll<HTMLButtonElement>('.ctx-menu button'))[2];
    expect(item.className).toBe('accent');
    expect(item.previousElementSibling!.tagName).toBe('HR');
    expect(item.nextElementSibling!.tagName).toBe('HR');

    item.click();
    await settle(fixture);
    expect(c.menuType()).toBeNull();
    expect(c.topValues()).toEqual({ path: '@service', label: 'Service' });
    expect(calls[0].q).toEqual({ filter: "select count(*) where @l = 'Information' group by @service", from: FROM, to: undefined });
  });

  it('the Level menu has none: the level chips already count each level', async () => {
    const c = await detail({ touch: true });
    c.menuType.set('level');
    await settle(fixture);

    expect(ctxItems()).toEqual(['Only this level', 'Exclude this level']);
  });

  it('is not offered where the host has no list to count, nor over a table', async () => {
    let c = await detail({ touch: true, topValuesRange: null });
    expect(c.canTopValues()).toBe(false);
    c.menuType.set('service');
    await settle(fixture);
    expect(ctxItems()).toEqual(['Only this service', 'Exclude this service', 'Copy name']);
    c.menuType.set(null);
    c.propMenu.set({ entry: prop(c, 'Provider') });
    await settle(fixture);
    expect(sheetItems()).not.toContain('Top values');

    TestBed.resetTestingModule();
    c = await detail({ touch: true, currentFilter: 'select count(*) group by @l' });
    expect(c.canTopValues()).toBe(false);
  });

  it('on a phone: a row after "Add to filter with OR" in the property\u2019s sheet, which opens the sheet of its values', async () => {
    const c = await detail({ touch: true, phone: true });
    c.propMenu.set({ entry: prop(c, 'Provider') });
    await settle(fixture);

    expect(sheetItems().slice(0, 6)).toEqual([
      'Filter by this value', 'Exclude this value', 'Add to filter with AND', 'Add to filter with OR', 'Top values', 'Copy value',
    ]);
    const row = Array.from(document.querySelectorAll<HTMLButtonElement>('.bs-act'))[4];
    expect(row.classList.contains('bs-act--accent')).toBe(true);
    expect(text(row.querySelector('.bs-act-b'))).toBe('the most frequent values of Provider');

    row.click();
    await settle(fixture);

    expect(c.propMenu()).toBeNull();
    expect(c.topValues()).toEqual({ path: 'Provider', label: 'Provider' });
    const sheet = el.querySelector('app-bottom-sheet [role=dialog]')!;
    expect(sheet.getAttribute('aria-label')).toBe('Top values of Provider');
    expect(calls[0].q).toEqual({ filter: QUERY, from: FROM, to: undefined });
    // The event stays under the sheet as it was.
    expect(el.querySelector('.d-facts')).not.toBeNull();

    calls[0].out.next(answer());
    await settle(fixture);
    expect(sheet.querySelectorAll('.tvs-row')).toHaveLength(8);

    sheet.querySelector<HTMLButtonElement>('.tvs-open')!.click();
    await settle(fixture);
    expect(picked).toEqual([QUERY]);
    expect(c.topValues()).toBeNull();
    expect(el.querySelector('app-bottom-sheet')).toBeNull();
  });

  it('on a phone: the sheet\u2019s cross closes it', async () => {
    const c = await detail({ touch: true, phone: true });
    c.propMenu.set({ entry: prop(c, 'Provider') });
    await settle(fixture);
    c.propTopValues();
    await settle(fixture);

    el.querySelector<HTMLButtonElement>('.tvs-close')!.click();
    await settle(fixture);
    expect(c.topValues()).toBeNull();
    expect(picked).toEqual([]);
  });

  it('is not offered for an object or a list, which has no one value to count', async () => {
    const c = await detail({ touch: true });
    c.propMenu.set({ entry: prop(c, 'Buyer') });
    await settle(fixture);

    expect(sheetItems()).toContain('Add to filter with OR');
    expect(sheetItems()).not.toContain('Top values');
  });

  it('is not offered for a node of a JSON or XML document, whose other actions stay', async () => {
    const c = await detail({ touch: true });
    const expr = "fromXml(Body, '/Reply/ErrorCode')";
    const node = { expr, condition: (neq: boolean) => `${expr} ${neq ? '<>' : '='} 13`, any: null };
    c.propMenu.set({ entry: { path: expr, label: expr, value: '13', raw: '13', isStructured: false, node } });
    await settle(fixture);

    expect(sheetItems()).toContain('Add to filter with OR');
    expect(sheetItems()).not.toContain('Top values');
    expect(c.propCountable()).toBe(false);

    c.propTopValues();                             // nor by a call that got past the menu
    await settle(fixture);
    expect(c.topValues()).toBeNull();
    expect(calls).toHaveLength(0);

    // The value of a property is counted, as before.
    c.propMenu.set({ entry: prop(c, 'Provider') });
    await settle(fixture);
    expect(sheetItems()).toContain('Top values');
  });

  it('in the drawer: the view takes the Overview\u2019s place, and "Overview" brings it back', async () => {
    const c = await detail();
    expect(el.querySelector('.d-facts')).not.toBeNull();

    c.propMenu.set({ entry: prop(c, 'Provider') });
    c.propTopValues();
    await settle(fixture);

    expect(c.propMenu()).toBeNull();
    expect(el.querySelector('.d-facts, .d-props')).toBeNull();
    const view = el.querySelector('app-events-top-values')!;
    expect(text(view.querySelector('.tv-title'))).toBe('Top values of Provider');
    expect(el.querySelector('app-bottom-sheet')).toBeNull();
    // The tabs stay, the Overview's lit.
    expect(text(el.querySelector('.ev-tabs button.active'))).toBe('Overview');

    calls[0].out.next(answer());
    await settle(fixture);
    view.querySelectorAll<HTMLButtonElement>('.tv-row')[1].querySelector<HTMLButtonElement>('.tv-eq')!.click();
    expect(picked).toEqual(["(@l = 'Information') and Provider = 'kaspi'"]);
    expect(c.topValues()).not.toBeNull();        // the view stays, for the filter the page now has

    view.querySelector<HTMLButtonElement>('.tv-back')!.click();
    await settle(fixture);
    expect(c.topValues()).toBeNull();
    expect(el.querySelector('app-events-top-values')).toBeNull();
    expect(el.querySelector('.d-facts')).not.toBeNull();
  });

  it('in the drawer: asked from the JSON tab, it opens on the Overview', async () => {
    const c = await detail();
    c.detailTab.set('json');
    await settle(fixture);

    c.propMenu.set({ entry: { path: 'Buyer.Id', label: 'Buyer.Id', value: '5', raw: 5, isStructured: false } });
    c.propTopValues();
    await settle(fixture);

    expect(c.detailTab()).toBe('overview');
    expect(calls[0].q.filter).toBe("select count(*) where @l = 'Information' group by Buyer.Id");
    expect(text(el.querySelector('.tv-title'))).toBe('Top values of Buyer.Id');
  });

  it('in the drawer: another tab hides the view and the Overview has it still', async () => {
    const c = await detail();
    c.propMenu.set({ entry: prop(c, 'Provider') });
    c.propTopValues();
    await settle(fixture);

    c.detailTab.set('json');
    await settle(fixture);
    expect(el.querySelector('app-events-top-values')).toBeNull();

    c.detailTab.set('overview');
    await settle(fixture);
    expect(el.querySelector('app-events-top-values')).not.toBeNull();
  });

  it('Escape leaves the view before it closes the drawer', async () => {
    const c = await detail();
    let closed = 0;
    c.closed.subscribe(() => closed++);
    c.propMenu.set({ entry: prop(c, 'Provider') });
    c.propTopValues();
    await settle(fixture);

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(c.topValues()).toBeNull();
    expect(closed).toBe(0);

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(closed).toBe(1);
  });

  it('another event has its Overview: the view was of the one before', async () => {
    const c = await detail();
    c.propMenu.set({ entry: prop(c, 'Provider') });
    c.propTopValues();
    await settle(fixture);
    expect(c.topValues()).not.toBeNull();

    fixture.componentRef.setInput('event', { ...EVENT, id: '8' });
    await settle(fixture);

    expect(c.topValues()).toBeNull();
    expect(el.querySelector('.d-facts')).not.toBeNull();
  });

  it('in the drawer: the property menu offers it for a value', async () => {
    const c = await detail();
    const button = el.querySelector<HTMLButtonElement>('.d-prop .d-menu-btn')!;
    button.click();
    await settle(fixture);

    const menu = document.querySelector('.cdk-overlay-container app-property-menu');
    expect(menu).not.toBeNull();
    const item = menu!.querySelector<HTMLButtonElement>('.pm-item--accent')!;
    expect(text(item)).toBe('Top values');

    item.click();
    await settle(fixture);
    expect(c.topValues()).toEqual({ path: 'PaymentId', label: 'PaymentId' });
    expect(c.propMenu()).toBeNull();
  });
  it('in the drawer: the property menu does not offer it for an object', async () => {
    const c = await detail();
    const rows = Array.from(el.querySelectorAll<HTMLElement>('.d-prop'));
    const buyer = rows.find(r => text(r.querySelector('.d-prop-k')) === 'Buyer')!;
    buyer.querySelector<HTMLButtonElement>('.d-menu-btn')!.click();
    await settle(fixture);

    const menu = document.querySelector('.cdk-overlay-container app-property-menu')!;
    expect(c.propMenu()!.entry.label).toBe('Buyer');
    expect(text(menu.querySelector('.pm-header'))).toBe('Buyer');
    expect(menu.querySelector('.pm-item--accent')).toBeNull();
    expect(Array.from(menu.querySelectorAll('.pm-item')).map(text)).toContain('Full value');
  });
});

describe('Top values — the range the page gives', () => {
  it('is the range a request of the page sends now', () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date(2026, 11, 13, 14, 30));
    try {
      TestBed.configureTestingModule({
        providers: [
          ...(providers() as []),
          { provide: ApiService, useValue: { ...api, streamEvents: () => NEVER, streamEventCounts: () => NEVER, recordSearch: () => of(undefined) } },
          EventsStore,
        ],
      });
      const store = TestBed.inject(EventsStore);

      expect(store.queryRange()).toEqual({ from: new Date(2026, 11, 12, 14, 30).toISOString(), to: undefined });

      store.seek(new Date(2026, 11, 13, 9, 0), new Date(2026, 11, 13, 10, 0));
      const range = store.queryRange();
      expect(range.from).toBe(new Date(2026, 11, 13, 9, 0).toISOString());
      expect(new Date(range.to!).getTime()).toBeGreaterThanOrEqual(new Date(2026, 11, 13, 10, 0).getTime());
      expect(new Date(range.to!).getTime()).toBeLessThan(new Date(2026, 11, 13, 10, 1).getTime());
    } finally { vi.useRealTimers(); }
  });
});
