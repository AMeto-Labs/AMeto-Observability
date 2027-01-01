import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { EventDto } from '../../../../core/models/event.model';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { LARGE_DOCUMENT } from '../../../../shared/utils/document-tree';
import { EventDetailComponent } from './event-detail';

/**
 * A property whose text is a JSON or XML document is shown as its tree at once (canvas, «JSON и XML
 * в событии — сразу деревом»), and a node of it is filtered by as a property is.
 */
describe('Event detail — a document in a property', () => {
  let fixture: ComponentFixture<EventDetailComponent>;
  let filters: string[];

  const REPLY = '<Reply Version="2.0"><ErrorCode>13</ErrorCode><Rows><Row>1</Row><Row>2</Row></Rows></Reply>';
  const event = (props: Record<string, unknown>, tr = 'ab'.repeat(16)): EventDto =>
    ({ '@t': '2026-10-01T09:00:00.0000000Z', '@mt': 'x', '@l': 'Information', '@tr': tr, id: '1', props } as EventDto);

  const show = async (ev: EventDto, filter = '') => {
    fixture.componentRef.setInput('event', ev);
    fixture.componentRef.setInput('currentFilter', filter);
    await fixture.whenStable();
  };
  const el   = () => fixture.nativeElement as HTMLElement;
  const all  = (selector: string) => Array.from(el().querySelectorAll<HTMLElement>(selector));
  const line = (name: string) => all('.dv-line').find(l => l.querySelector('.dv-name')?.textContent === name)!;
  const press = async (target: HTMLElement) => { target.click(); await fixture.whenStable(); };
  /** The shared menu of a node, drawn in the page's overlay: its items by their words. */
  const menu = async (name: string) => {
    await press(line(name).querySelector<HTMLElement>('.dv-menu')!);
    return (words: string) => Array.from(document.querySelectorAll<HTMLElement>('.prop-menu .pm-item, .prop-menu .pm-row'))
      .find(i => i.textContent!.includes(words));
  };

  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: AuthService, useValue: { can: () => true } },
        { provide: ApiService, useValue: new Proxy({}, { get: () => () => of([]) }) },
      ],
    });
    fixture = TestBed.createComponent(EventDetailComponent);
    filters = [];
    fixture.componentInstance.filterSelected.subscribe(f => filters.push(f));
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  });

  it('is a tree, open, beside properties that are plain text', async () => {
    await show(event({ Body: REPLY, Payload: '{"order":{"id":5}}', Url: 'https://partner.example/a', Note: '[1] of [2]' }));
    expect(all('.dv-badge').map(b => b.textContent)).toEqual(['XML', 'JSON']);
    expect(all('.dv-name').map(n => n.textContent)).toEqual(
      ['Reply', '@Version', 'ErrorCode', 'Rows', 'Row [1]', 'Row [2]', 'order', 'id']);
    expect(line('ErrorCode').querySelector('.dv-value')!.textContent).toBe('13');
    expect(all('app-json-viewer')).toHaveLength(2);
  });

  it('opens a node as a column of a query, in the window its event is in', async () => {
    const opened: URL[] = [];
    vi.stubGlobal('open', (address: string) => { opened.push(new URL(address, 'http://ameto.test')); return null; });
    const ago = (hours: number) => ({ ...event({ Body: REPLY }), '@t': new Date(Date.now() - hours * 3_600_000).toISOString() });

    await show(ago(1));
    await press((await menu('ErrorCode'))('In the Query page')!);
    expect(opened[0].pathname).toBe('/query');
    expect([...opened[0].searchParams.keys()]).toEqual(['q']);
    expect(opened[0].searchParams.get('q')).toBe(
      "select @t, @service, fromXml(Body, '/Reply/ErrorCode') as ErrorCode\nfrom events\nwhere fromXml(Body, '/Reply/ErrorCode') is not null\nlimit 100");

    await show({ ...ago(100), id: '2' });
    await press((await menu('ErrorCode'))('In the Query page')!);
    const window = opened[1].searchParams;
    expect(window.get('preset')).toBe('custom');
    const [from, at, to] = [window.get('from')!, ago(100)['@t'], window.get('to')!].map(t => new Date(t).getTime());
    expect(from).toBeLessThan(at);
    expect(to).toBeGreaterThan(at);
  });

  it('filters by a node, alone and beside the filter there is', async () => {
    await show(event({ Body: REPLY }), 'from events where A = 1 or B = 2');
    await press((await menu('ErrorCode'))('Search by key')!.querySelectorAll('button')[0]);
    await press((await menu('ErrorCode'))('And expression')!.querySelectorAll('button')[1]);
    await press((await menu('Row [2]'))('Any element')!.querySelectorAll('button')[0]);
    expect(filters).toEqual([
      "fromXml(Body, '/Reply/ErrorCode') = '13'",
      "from events where (A = 1 or B = 2) and fromXml(Body, '/Reply/ErrorCode') <> '13'",
      `fromXml(Body, 'count(/Reply/Rows/Row[.="2"])') > 0`,
    ]);
  });

  it('asks for the whole traces of a value, and only where the event has a trace', async () => {
    await show(event({ Body: REPLY }));
    await press((await menu('ErrorCode'))('All events of traces with this value')!);
    expect(filters).toEqual(["@tr in (select @tr where fromXml(Body, '/Reply/ErrorCode') = '13')"]);

    await show(event({ Body: REPLY }, ''));
    expect((await menu('ErrorCode'))('All events of traces with this value')).toBeUndefined();
  });

  it('folds, and stays folded in the next event', async () => {
    await show(event({ Body: REPLY }));
    await press(all('.dv-fold')[0]);
    expect(all('.dv-line')).toHaveLength(0);
    await show(event({ Body: '<Inquiry><Account>acc-1</Account></Inquiry>' }));
    expect(all('.dv-preview')[0].textContent).toBe('<Inquiry><Account>acc-1</Account></Inquiry>');
    await press(all('.dv-folded')[0]);
    expect(all('.dv-name').map(n => n.textContent)).toEqual(['Inquiry', 'Account']);
  });

  it('is read as text too, with line breaks', async () => {
    await show(event({ Body: '<a><b>1</b></a>' }));
    await press(all('.dv-seg button')[1]);
    expect(el().querySelector('.dv-text')!.textContent).toBe('<a>\n  <b>1</b>\n</a>');
  });

  it('that is cut off stays text, and says why', async () => {
    await show(event({ Body: REPLY.slice(0, 40) }));
    expect(all('app-document-view')).toHaveLength(0);
    expect(el().querySelector('.d-doc-word')!.textContent).toContain('Starts like XML');
  });

  it('that is large is read when it is asked for, and a long list is drawn in parts', async () => {
    const rows = 450;
    await show(event({ Body: `<Rows>${`<Row>${'x'.repeat(LARGE_DOCUMENT / rows)}</Row>`.repeat(rows)}</Rows>` }));
    expect(all('.dv-line')).toHaveLength(0);
    await press(all('.dv-ask')[0]);
    expect(all('.dv-leaf')).toHaveLength(200);
    await press(all('.dv-more')[0]);
    await press(all('.dv-more')[0]);
    expect(all('.dv-leaf')).toHaveLength(rows);
    expect(all('.dv-more')).toHaveLength(0);
  });

  it('inside an object is a line of its own that opens', async () => {
    await show(event({ Request: { Body: '<a><b>1</b></a>', N: 1 } }));
    await press(all('.jv-toggle')[0]);
    expect(all('.dv-folded')).toHaveLength(1);
    await press(all('.dv-folded')[0]);
    await press((await menu('b'))('Search by key')!.querySelectorAll('button')[0]);
    expect(filters).toEqual(["fromXml(Request.Body, '/a/b') = '1'"]);

    await press(all('[aria-label="View the full value"]')[0]);
    expect(fixture.componentInstance.valueModal()).toEqual({ path: 'Request.Body', text: '<a>\n  <b>1</b>\n</a>' });
  });

  it('a node is copied as its text or its part of the document, and its path as the expression that reads it', async () => {
    const copied: string[] = [];
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText: async (t: string) => { copied.push(t); } } }));
    await show(event({ Body: '<a><b>1</b></a>' }));
    await press((await menu('a'))('Value')!);
    await press((await menu('b'))('Value')!);
    await press((await menu('b'))('Path')!);
    expect(copied).toEqual(['<a><b>1</b></a>', '1', "fromXml(Body, '/a/b')"]);
  });
});
