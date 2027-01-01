import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanDto, SpanMoreDto, TraceRead, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * WHAT A SPAN SAYS BESIDES ITS ATTRIBUTES, ON THE PAGE: a failed span opens at its exception and says why it failed, a tab is there
 * only for what the span has, its bar shows where its events were, and a link leads to its trace. From a value of an event, and from why
 * the span failed, a menu leads to all the traces with the same.
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

// jsdom does no layout, so the virtualizer would render nothing into a 0px viewport (as in the
// sibling specs).
Object.defineProperty(HTMLElement.prototype, 'offsetHeight', {
  configurable: true,
  get(this: HTMLElement) { return this.classList.contains('trace-rows') ? 600 : 62; },
});

const T0 = 1_700_000_000_000_000_000;
const MS = 1_000_000;
const HERE = '5b1f0c7a9e3d4286b0c19d7e42af6810', THERE = '91ce77d2045b4a1ba6f0e83b5c2d9f04';

const span = (spanId: string, atMs: number, lastedMs: number, more: Partial<SpanDto> = {}): SpanDto => ({
  traceId: HERE, spanId, parentSpanId: spanId === 'root' ? '' : 'root', name: 'op ' + spanId, serviceName: 'gateway', kind: 'Internal',
  status: 'Ok', httpStatusCode: null, startTimeUnixNano: T0 + atMs * MS, durationNanos: lastedMs * MS, attributes: {}, ...more,
});
const ROOT   = span('root', 0, 400, { status: 'Error' });
const CHARGE = span('charge', 100, 300, {
  status: 'Error', statusMessage: 'The bank did not an…', eventCount: 40,
  events: [{ name: 'retry.scheduled', at: 20 * MS }, { name: 'late', at: null }, { name: 'exception', at: 200 * MS }],
  exception: { type: 'TimeoutException', message: 'no answer' },
});
const BATCH = span('batch', 10, 40, { linkCount: 2 });
const HANDLED = span('handled', 60, 20, { eventCount: 1, events: [{ name: 'exception', at: MS }], exception: { type: 'IOException', message: 'tried again' } });

const whole = (more: Partial<SpanMoreDto>): SpanMoreDto => ({
  statusMessage: null, events: [], links: [], droppedEvents: 0, droppedLinks: 0, leftOutEvents: 0, leftOutLinks: 0, ...more,
});

describe('what a span says besides its attributes, on the page', () => {
  async function boot(spans: SpanDto[] = [ROOT, BATCH, HANDLED, CHARGE]) {
    const traces: [string, Subject<TraceRead>][] = [];
    const wholes: [string, Subject<SpanMoreDto>][] = [];
    const api: Partial<ApiService> = {
      streamTraceList:  () => of({ kind: 'end', end: { complete: true, reason: 'exhausted' } } as StreamFrame<TraceRowDto>),
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         (id: string) => { const answer = new Subject<TraceRead>(); traces.push([id, answer]); return answer; },
      getSpanMore:      (trace: string, id: string) => { const answer = new Subject<SpanMoreDto>(); wholes.push([`${trace}/${id}`, answer]); return answer; },
      getTraceLogs:     () => NEVER as any,
      getServiceGraph:  () => NEVER as any,
      getFlamegraph:    () => NEVER as any,
    };
    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(false), can: () => true } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const fixture = TestBed.createComponent(TracesComponent);
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    const answer = async (all: SpanDto[]) => { const s = traces.at(-1)![1]; s.next({ spans: all, gap: null }); s.complete(); await settle(); };
    const tabs = () => [...root.querySelectorAll<HTMLElement>('.stab')];
    await settle();
    (fixture.componentInstance as any).openTrace(HERE);
    await settle();
    await answer(spans);
    return {
      traces, wholes, answer, root, text,
      open:  async (name: string) => { [...root.querySelectorAll<HTMLElement>('.wf-row')].find(r => text(r.querySelector('.wf-op')) === 'op ' + name)!.click(); await settle(); },
      again: async () => { (fixture.componentInstance as any).openTrace(HERE); await settle(); await answer(spans.map(s => ({ ...s }))); },
      read:  async (more: SpanMoreDto) => { const s = wholes.at(-1)![1]; s.next(more); s.complete(); await settle(); },
      fail:  async () => { wholes.at(-1)![1].error(new Error('503')); await settle(); },
      click: async (what: string) => { root.querySelector<HTMLElement>(what)!.click(); await settle(); },
      /** What the open menu is of, its groups, and the value it has; null when none is open. */
      menu: () => {
        const of = root.querySelector('app-property-menu .pm-header');
        return of && { key: text(of), of: of.getAttribute('title'), groups: [...root.querySelectorAll('app-property-menu .pm-section')].map(text) };
      },
      /** A row of its Find group, `=` or `≠`. */
      find:  async (row: string, neq = false) => {
        const found = [...root.querySelectorAll('app-property-menu .pm-row')].find(r => text(r.querySelector('.pm-label')) === row)!;
        found.querySelectorAll<HTMLElement>('.pm-op')[neq ? 1 : 0].click();
        await settle();
        return (fixture.componentInstance as any).traceqlInput as string;
      },
      query: () => (fixture.componentInstance as any).traceqlInput as string,
      settle,
      tab:   async (name: string) => { tabs().find(t => text(t)!.startsWith(name))!.click(); await settle(); },
      tabs:  () => tabs().map(text),
      at:    () => text(root.querySelector('.stab.active')),
      status: () => [...root.querySelectorAll('.sd-field--status .sd-val > *')].map(text),
      selected: () => text(root.querySelector('.wf-row.selected-span .wf-op')),
      /** Where the marks on the bar of each span are, an exception with a star. */
      marks: () => Object.fromEntries([...root.querySelectorAll('.wf-row')].map(r => [text(r.querySelector('.wf-op')),
        [...r.querySelectorAll<HTMLElement>('.wf-mark')].map(m => parseFloat(m.style.left) + (m.classList.contains('exc') ? '*' : ''))])),
    };
  }

  afterEach(() => TestBed.resetTestingModule());

  it('opens a failed span at its exception, with a tab for each thing it has', async () => {
    const page = await boot();
    await page.open('charge');
    expect(page.tabs()).toEqual(['Exception', 'Events (40)', 'Tags (0)', 'Logs']);
    expect(page.at()).toBe('Exception');
    expect(page.text(page.root.querySelector('.exc-says'))).toBe('TimeoutException: no answer');
    expect(page.wholes.map(w => w[0])).toEqual([HERE + '/charge']);

    await page.read(whole({ events: [{ name: 'exception', at: 200 * MS, attributes: { 'exception.type': 'TimeoutException', 'exception.stacktrace': 'at Bank' } }] }));
    expect(page.root.querySelector('.exc-stack')!.textContent).toBe('at Bank');
    await page.tab('Events');
    expect(page.root.querySelectorAll('.more-table tbody tr').length).toBe(1);
    await page.click('.more-table tr.exc');
    expect(page.at()).toBe('Exception');
    await page.tab('Tags');
    expect([page.at(), page.root.querySelector('app-span-more')]).toEqual(['Tags (0)', null]);
  });

  it('reads the rest of a span again when asked', async () => {
    const page = await boot();
    await page.open('charge');
    await page.fail();
    document.body.append(page.root);                       // for a focus to be somewhere
    page.root.querySelector<HTMLElement>('app-span-more .read-again')!.focus();
    await page.click('app-span-more .read-again');
    expect(page.wholes.map(w => w[0])).toEqual([HERE + '/charge', HERE + '/charge']);
    expect(document.activeElement).toBe(page.root.querySelector('app-span-more'));   // the button is gone, and not to the top of the page
    await page.read(whole({ events: [{ name: 'exception', at: 200 * MS, attributes: { 'exception.stacktrace': 'at Bank' } }] }));
    expect([page.text(page.root.querySelector('.exc-stack')), page.root.querySelector('app-span-more .read-again')]).toEqual(['at Bank', null]);
  });

  it('opens any other at its tags, and has no tab for what it has not', async () => {
    const page = await boot();
    for (const [name, tabs] of [
      ['root', ['Tags (0)', 'Logs']], ['batch', ['Links (2)', 'Tags (0)', 'Logs']], ['handled', ['Exception', 'Events (1)', 'Tags (0)', 'Logs']],
    ] as const) {
      await page.open(name);
      expect({ name, tabs: page.tabs(), at: page.at() }).toEqual({ name, tabs, at: 'Tags (0)' });
    }
    expect(page.wholes.map(w => w[0])).toEqual([HERE + '/batch', HERE + '/handled']);   // of the root its trace brought all
  });

  it('has a tab for what a span had, too, when none of it is here', async () => {
    const page = await boot([ROOT, span('cut', 1, 2, { eventCount: 0, events: [], linkCount: 0 })]);
    await page.open('cut');
    expect([page.tabs(), page.at()]).toEqual([['Events (0)', 'Links (0)', 'Tags (0)', 'Logs'], 'Tags (0)']);
    await page.read(whole({ droppedEvents: 12, leftOutLinks: 1 }));
    await page.tab('Events');
    expect(page.text(page.root.querySelector('app-span-more'))).toBe('12 events were left out by the sender');
    await page.tab('Links');
    expect(page.text(page.root.querySelector('app-span-more'))).toBe('1 link was left out');
  });

  it('says why a span failed, and all of it once it is read', async () => {
    const page = await boot();
    await page.open('root');
    expect(page.status()).toEqual(['Error']);
    await page.open('charge');
    expect(page.status()).toEqual(['Error', 'The bank did not an…']);
    await page.read(whole({ statusMessage: 'The bank did not answer in 280 ms' }));
    expect(page.status()).toEqual(['Error', 'The bank did not answer in 280 ms']);
    await page.open('handled');
    expect(page.status()).toEqual([]);
  });

  it('leads from an exception to the traces with the same', async () => {
    const page = await boot();
    await page.open('charge');
    await page.click('app-span-more .tag-menu-btn');
    expect(page.menu()).toEqual({ key: 'event.exception.type', of: 'event.exception.type = TimeoutException', groups: ['Copy', 'Find'] });
    expect(page.root.querySelectorAll('app-span-more .open').length).toBe(1);
    expect(await page.find('Search by key')).toBe('{ event.exception.type = "TimeoutException" }');
    expect([page.menu(), page.root.querySelectorAll('app-span-more .open').length]).toEqual([null, 0]);
    expect(page.root.querySelector<HTMLInputElement>('.tql-input')!.value).toBe('{ event.exception.type = "TimeoutException" }');

    await page.click('app-span-more .tag-menu-btn');
    await page.click('app-span-more');                     // anywhere else closes it
    expect(page.menu()).toBeNull();
  });

  it('does not search for the beginning of an exception, whose rest is not here', async () => {
    const page = await boot([ROOT, span('cut', 1, 2, { status: 'Error', eventCount: 1, events: [{ name: 'exception', at: MS }], exception: { type: '', message: 'The bank did n…' } })]);
    await page.open('cut');
    await page.click('app-span-more .tag-menu-btn');
    expect(page.menu()).toEqual({ key: 'event.exception.message', of: 'event.exception.message = The bank did n…', groups: ['Copy'] });
    await page.read(whole({ events: [{ name: 'exception', at: MS, attributes: { 'exception.message': 'The bank did not answer' } }] }));
    await page.click('app-span-more .tag-menu-btn');
    expect(await page.find('Search by key')).toBe('{ event.exception.message = "The bank did not answer" }');
  });

  it('leads from a value of an event to the traces with the same, a number as a number', async () => {
    const page = await boot();
    await page.open('charge');
    await page.read(whole({ events: [{ name: 'retry.scheduled', at: MS, attributes: { attempt: '2', 'retry-after': '5s', name: 'x', 'two words': 'x', batch: '' } }] }));
    await page.tab('Events');
    const pair = async (key: string) => {
      [...page.root.querySelectorAll<HTMLElement>('.pair.asks')].find(p => page.text(p)!.startsWith(key + ':'))!.click();
      await page.settle();
    };
    await pair('attempt');
    expect(await page.find('Search by key', true)).toBe('{ event.attempt != 2 }');
    await pair('retry-after');
    expect(await page.find('And expression')).toBe('{ (event.attempt != 2) && event.retry-after = "5s" }');

    // What no query can ask for is there to be copied: `event.name` is the event's own name, a key with a space is no name in TraceQL,
    // and an empty text may be a list that the server does not write out.
    for (const [key, called] of [['name', 'name'], ['two words', 'two words'], ['batch', 'event.batch']]) {
      await pair(key);
      expect(page.menu()).toMatchObject({ key: called, groups: ['Copy'] });
    }
  });

  // A query reads 1.10 as 1.1, and 9007199254740993 as the number before it: in quotes each is itself alone.
  it('asks for a number as one only where that is the one it is', async () => {
    const values = { status: '504', share: '0.375', below: '-3', version: '1.10', code: '007', id: '1234567890123456789', even: '9007199254740992', huge: '9'.repeat(310), tiny: '1e-7', comma: '0,375' };
    const page = await boot([ROOT, span('tagged', 1, 2, { attributes: values })]);
    await page.open('tagged');
    const asked: string[] = [];
    for (const key of Object.keys(values)) {
      [...page.root.querySelectorAll('.tags-table tr')].find(r => page.text(r.querySelector('.tag-key')) === key)!.querySelector<HTMLElement>('.tag-menu-btn')!.click();
      await page.settle();
      asked.push(await page.find('Search by key'));
    }
    expect(asked).toEqual(['{ .status = 504 }', '{ .share = 0.375 }', '{ .below = -3 }', '{ .version = "1.10" }', '{ .code = "007" }',
                           '{ .id = "1234567890123456789" }', '{ .even = "9007199254740992" }', `{ .huge = "${values.huge}" }`, '{ .tiny = "1e-7" }', '{ .comma = "0,375" }']);
  });

  it('leads from why a span failed to the traces that say the same, once all of it is here', async () => {
    const page = await boot([ROOT, CHARGE, span('brief', 1, 2, { status: 'Error', statusMessage: 'no route', eventCount: 1 })]);
    const button = () => page.root.querySelector<HTMLElement>('.sd-field--status .tag-menu-btn')!;
    await page.open('root');
    await page.click('.sd-field--status .tag-menu-btn');
    expect(page.menu()).toEqual({ key: 'Status', of: 'Status = Error', groups: ['Copy'] });   // it does not say why
    expect(button().title).toBe('Copy');

    await page.open('brief');
    await page.click('.sd-field--status .tag-menu-btn');
    expect(page.menu()!.groups).toEqual(['Copy', 'Find']);                                     // still being read, and all of this is here
    expect(button().title).toBe('Filter / copy');

    await page.open('charge');
    for (const end of [async () => { /* being read */ }, page.fail]) {
      await end();
      await page.click('.sd-field--status .tag-menu-btn');
      expect(page.menu()).toEqual({ key: 'statusMessage', of: 'statusMessage = The bank did not an…', groups: ['Copy'] });
    }
    await page.click('app-span-more .read-again');
    await page.read(whole({ statusMessage: '504' }));
    await page.click('.sd-field--status .tag-menu-btn');
    expect(await page.find('Search by key')).toBe('{ statusMessage = "504" }');   // a text that looks like a number

    await page.open('brief');
    await page.read(whole({ statusMessage: 'and so on…' }));
    await page.click('.sd-field--status .tag-menu-btn');
    expect(await page.find('Search by key')).toBe('{ statusMessage = "and so on…" }');   // its sender's own mark
  });

  it('begins a query about an event with an example, and completes its words', async () => {
    const page = await boot();
    const input = () => page.root.querySelector<HTMLInputElement>('.tql-input')!;
    await page.open('charge');
    await page.click('app-span-more .tag-menu-btn');
    await page.find('Search by key');
    [...page.root.querySelectorAll<HTMLElement>('.tql-hint-chip')].find(chip => page.text(chip) === '{ event:name = "exception" }')!.click();
    await page.settle();
    expect(input().value).toBe("{ event:name = 'exception' }");

    input().value = '{ event:';
    input().dispatchEvent(new Event('input'));
    input().setSelectionRange(8, 8);
    input().dispatchEvent(new KeyboardEvent('keydown', { ctrlKey: true, code: 'Space' }));
    await page.settle();
    input().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    await page.settle();
    expect([input().value, page.query()]).toEqual(['{ event:name', '{ event:name']);
  });

  // It goes in the address of the request, of which a server reads 8 KB.
  it('does not search for a value too long to be asked for', async () => {
    const failed = (id: string) => span(id, 1, 2, { status: 'Error', statusMessage: 'ы…' });
    const page = await boot([ROOT, failed('a'), failed('b')]);
    const groupsOf = async (name: string, statusMessage: string) => {
      await page.open(name);
      await page.read(whole({ statusMessage }));
      await page.click('.sd-field--status .tag-menu-btn');
      return page.menu()!.groups;
    };
    expect(await groupsOf('a', 'ы'.repeat(900))).toEqual(['Copy', 'Find']);
    expect(await groupsOf('b', 'ы'.repeat(1_100))).toEqual(['Copy']);
  });

  it('opens a menu under what was pressed on the keyboard, and where a mouse was', async () => {
    const page = await boot();
    await page.open('charge');
    const button = page.root.querySelector<HTMLElement>('app-span-more .tag-menu-btn')!;
    button.getBoundingClientRect = () => ({ left: 300, bottom: 200 }) as DOMRect;
    const at = async (detail: number) => {
      button.dispatchEvent(new MouseEvent('click', { bubbles: true, clientX: 310, clientY: 190, detail }));
      await page.settle();
      const menu = page.root.querySelector<HTMLElement>('.prop-menu')!;
      return [menu.style.left, menu.style.top];
    };
    expect([await at(1), await at(0)]).toEqual([['310px', '190px'], ['300px', '200px']]);
  });

  it('marks on the bar of a span where its events were, one for those at one place', async () => {
    const crowd = span('crowd', 0, 400, { eventCount: 5, events: [
      { name: 'a', at: 99.9 * MS }, { name: 'exception', at: 100 * MS }, { name: 'b', at: 100.2 * MS }, { name: 'before', at: -5 * MS }, { name: 'after', at: 500 * MS },
    ] });
    const page = await boot([ROOT, CHARGE, crowd]);
    expect(page.marks()).toEqual({ 'op root': [], 'op charge': ['30', '75*'], 'op crowd': ['0', '100', '25*'] });
    expect(page.root.querySelector<HTMLElement>('.wf-mark.exc')!.title).toBe('exception +100.00 ms');
  });

  it('goes by a link to its trace, and in the trace that is open to the span', async () => {
    const page = await boot();
    await page.open('batch');
    await page.tab('Links');
    await page.read(whole({ links: [{ traceId: HERE, spanId: 'charge', attributes: {} }, { traceId: THERE, spanId: 'x', attributes: {} }] }));
    await page.click('button.link-id');
    expect([page.selected(), page.at(), page.traces.length]).toEqual(['op charge', 'Exception', 1]);

    await page.open('batch');
    await page.read(whole({ links: [{ traceId: HERE, spanId: 'batch', attributes: {} }, { traceId: THERE, spanId: 'x', attributes: {} }] }));
    await page.tab('Links');
    await page.click('button.link-id');   // to itself: it stays open
    expect(page.selected()).toBe('op batch');
    await page.click('tr:nth-child(2) button.link-id');
    expect([page.traces.map(t => t[0]), page.selected()]).toEqual([[HERE, THERE], null]);
  });

  it('reads the trace again for a span of it that is not here', async () => {
    const page = await boot();
    await page.open('batch');
    await page.tab('Links');
    await page.read(whole({ links: [{ traceId: HERE, spanId: 'late', attributes: {} }] }));
    await page.click('button.link-id');
    expect([page.traces.map(t => t[0]), page.selected()]).toEqual([[HERE, HERE], 'op batch']);
    await page.answer([ROOT, BATCH, span('late', 50, 5)]);
    await page.click('button.link-id');
    expect([page.traces.length, page.selected()]).toEqual([2, 'op late']);
  });

  it('keeps the tab and what was read when the trace is read again', async () => {
    const page = await boot();
    await page.open('charge');
    await page.read(whole({ events: [{ name: 'retry.scheduled', at: MS, attributes: { attempt: '1' } }] }));
    await page.tab('Events');
    await page.again();
    expect([page.selected(), page.at(), page.wholes.length]).toEqual(['op charge', 'Events (40)', 1]);
    expect(page.text(page.root.querySelector('.more-table .ev-more'))).toBe('attempt: 1');
  });
});
