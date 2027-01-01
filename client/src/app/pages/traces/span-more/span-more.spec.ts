import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { SpanDto, SpanEventDto, SpanLinkDto, SpanMoreDto } from '../../../core/models/span.model';
import { EventValueAsked, SpanMoreComponent, SpanMoreTab, offsetLabel } from './span-more';
import { WholeSpan } from './whole-span';

const MS = 1_000_000;

const thrown = (type: string, message: string, stack: string, at: number | null, rest: Record<string, string> = {}): SpanEventDto => ({
  name: 'exception', at, attributes: { 'exception.type': type, 'exception.message': message, 'exception.stacktrace': stack, ...rest },
});
const RETRY: SpanEventDto = { name: 'retry.scheduled', at: 8.1 * MS, attributes: { attempt: '1', reason: 'connection reset' } };
const TIMEOUT = thrown('TimeoutException', 'The bank did not answer', '   at Bank.Charge()\n   at Api.Post()', 291.3 * MS, { 'exception.escaped': 'true' });
const LINKS: SpanLinkDto[] = [
  { traceId: '5b1f0c7a9e3d4286b0c19d7e42af6810', spanId: '0d9be1a7734c2f58', attributes: { 'messaging.message.id': 'm-10441' } },
  { traceId: '91ce77d2045b4a1ba6f0e83b5c2d9f04', spanId: '7ab1c3d5e9f00214', attributes: {} },
];
const whole = (more: Partial<SpanMoreDto> = {}): SpanMoreDto => ({
  statusMessage: null, events: [], links: [], droppedEvents: 0, droppedLinks: 0, leftOutEvents: 0, leftOutLinks: 0, ...more,
});

/** As its trace brings it: the events by name and time, the exception without its stack. */
const SPAN: SpanDto = {
  traceId: 't', spanId: 's', parentSpanId: '', name: 'POST /charge', serviceName: 'payments', kind: 'Server', status: 'Error',
  httpStatusCode: 504, startTimeUnixNano: 1, durationNanos: 294 * MS, attributes: {},
  eventCount: 2, events: [{ name: 'retry.scheduled', at: 8.1 * MS }, { name: 'exception', at: 291.3 * MS }],
  exception: { type: 'TimeoutException', message: 'The bank did not answer' }, linkCount: 2,
};

/** WHAT A SPAN SAYS BESIDES ITS ATTRIBUTES, tab by tab: from the brief at once, from the whole when it has come. */
describe('what a span says besides its attributes', () => {
  function show(tab: SpanMoreTab, read: WholeSpan, span: SpanDto = SPAN) {
    TestBed.configureTestingModule({
      imports: [SpanMoreComponent],
      providers: [{ provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) }],
    });
    const fixture = TestBed.createComponent(SpanMoreComponent);
    fixture.componentRef.setInput('span', span);
    fixture.componentRef.setInput('tab', tab);
    fixture.componentRef.setInput('whole', read);
    fixture.detectChanges();
    const asked: unknown[] = [];
    fixture.componentInstance.exceptionAsked.subscribe(() => asked.push('exception'));
    fixture.componentInstance.linkAsked.subscribe(link => asked.push(link));
    fixture.componentInstance.readAgain.subscribe(() => asked.push('again'));
    const values: EventValueAsked[] = [];
    fixture.componentInstance.valueAsked.subscribe(value => values.push(value));
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    return {
      asked, root, text,
      /** The values whose menu was asked for. */
      values: () => values.map(v => [v.key, v.value, v.isWhole]),
      /** The menu of the value asked for last is open, or none is. */
      openMenu: (open: boolean) => { fixture.componentRef.setInput('asking', open ? values.at(-1)!.of : null); fixture.detectChanges(); },
      give: (more: WholeSpan) => { fixture.componentRef.setInput('whole', more); fixture.detectChanges(); },
      exceptions: () => [...root.querySelectorAll('.exc-frame')].map(f =>
        [text(f.querySelector('.exc-says')), text(f.querySelector('.exc-at')), f.querySelector('.exc-stack')?.textContent ?? null]),
      rows:  () => [...root.querySelectorAll('tbody tr')].map(r => [...r.children].map(text)),
      red:   () => [...root.querySelectorAll('tbody tr')].map(r => r.classList.contains('exc')),
      notes: () => [...root.querySelectorAll('.ev-foot')].map(text),
      state: () => root.querySelector('.more-state .spin') ? 'reading' : text(root.querySelector('.more-state span')),
      click: (what: string, n = 0) => { root.querySelectorAll<HTMLElement>(what)[n].click(); fixture.detectChanges(); },
      look:  () => fixture.detectChanges(),
    };
  }
  afterEach(() => TestBed.resetTestingModule());

  it('tells a time from the start of the span, in the unit that reads best', () => {
    expect(([null, 0, 999, 1_000, 999_499, 999_500, 8_100_000, 291_300_000, 999_994_999, 999_995_000, 1_234_000_000, -5 * MS])
      .map(offsetLabel)).toEqual(
      ['—', '+0 ns', '+999 ns', '+1 µs', '+999 µs', '+1.00 ms', '+8.10 ms', '+291.30 ms', '+999.99 ms', '+1.000 s', '+1.234 s', '−5.00 ms']);
  });

  describe('its exceptions', () => {
    it('are the first of them without its stack until the whole is read', () => {
      const page = show('exception', 'reading');
      expect(page.exceptions()).toEqual([['TimeoutException: The bank did not answer', '+291.30 ms', null]]);
      expect(page.state()).toBe('reading');
    });

    it('are each of them with its stack, one under another', () => {
      const page = show('exception', whole({ events: [thrown('SocketException', 'reset', '   at Socket.Read()', 9 * MS), RETRY, TIMEOUT] }));
      expect(page.exceptions()).toEqual([
        ['SocketException: reset', '+9.00 ms', '   at Socket.Read()'],
        ['TimeoutException: The bank did not answer', '+291.30 ms', '   at Bank.Charge()\n   at Api.Post()'],
      ]);
      expect(page.state()).toBeNull();
    });

    it('say what there is of them', () => {
      const page = show('exception', whole({ events: [thrown('', 'only words', '', null), thrown('OnlyType', '', '', 0), { name: 'exception', at: 0, attributes: {} }] }));
      expect(page.exceptions()).toEqual([['only words', null, null], ['OnlyType', '+0 ns', null], ['exception', '+0 ns', null]]);
    });

    it('have a menu each, of the type, and of the words where there is no type', () => {
      const page = show('exception', whole({ events: [TIMEOUT, thrown('', 'only words', '', 0), { name: 'exception', at: 0, attributes: {} }] }));
      expect([...page.root.querySelectorAll('.exc-frame')].map(f => !!f.querySelector('.tag-menu-btn'))).toEqual([true, true, false]);
      page.click('.tag-menu-btn', 0);
      page.click('.tag-menu-btn', 1);
      expect(page.values()).toEqual([['exception.type', 'TimeoutException', true], ['exception.message', 'only words', true]]);

      const open = () => [...page.root.querySelectorAll('.tag-menu-btn')].map(b => b.classList.contains('open'));
      expect(open()).toEqual([false, false]);
      page.openMenu(true);
      expect(open()).toEqual([false, true]);
      page.openMenu(false);
      expect(open()).toEqual([false, false]);
    });

    // The brief has the beginning of a long text, and no span has the beginning for its value.
    it('say of a text that goes on that it is not all of it, until the whole is read', () => {
      const long = 'T'.repeat(400), page = show('exception', 'reading', { ...SPAN, exception: { type: 'T'.repeat(300) + '…', message: 'm' } });
      page.click('.tag-menu-btn');
      page.give('unread');
      page.click('.tag-menu-btn');
      page.give(whole({ events: [thrown(long, 'm', '', 0), thrown('Elided…', 'm', '', 0)] }));
      page.click('.tag-menu-btn', 0);
      page.click('.tag-menu-btn', 1);
      expect(page.values().map(v => [v[1] === long ? 'long' : v[1].toString().slice(-7), v[2]])).toEqual(
        [['TTTTTT…', false], ['TTTTTT…', false], ['long', true], ['Elided…', true]]);
    });

    it('are copied when their stacks are here, or are not going to come', () => {
      const copyable = (read: WholeSpan) => {
        const button = show('exception', read).root.querySelector<HTMLButtonElement>('.exc-copy')!;
        TestBed.resetTestingModule();
        return !button.disabled;
      };
      expect([copyable('reading'), copyable('unread'), copyable(whole({ events: [TIMEOUT] }))]).toEqual([false, true, true]);
    });

    it('are copied one at a time, the stack with the words', async () => {
      const copied: string[] = [];
      const before = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
      Object.defineProperty(navigator, 'clipboard', { configurable: true, writable: true, value: { writeText: async (t: string) => { copied.push(t); } } });
      onTestFinished(() => {                                                  // the specs of a worker share one navigator
        if (before) Object.defineProperty(navigator, 'clipboard', before);
        else delete (navigator as { clipboard?: unknown }).clipboard;
      });
      vi.useFakeTimers();
      onTestFinished(() => { vi.useRealTimers(); });
      const page = show('exception', whole({ events: [thrown('SocketException', 'reset', '', 0), TIMEOUT] }));
      const checks = async (ms: number) => { await vi.advanceTimersByTimeAsync(ms); page.look(); return [...page.root.querySelectorAll('.exc-copy svg')].map(i => i.classList.contains('lucide-check')); };
      page.click('.exc-copy', 1);
      expect(await checks(1_400)).toEqual([false, true]);
      expect(await checks(200)).toEqual([false, false]);
      expect(copied).toEqual(['TimeoutException: The bank did not answer\n   at Bank.Charge()\n   at Api.Post()']);

      // The mark of the second is there as long as one's own.
      page.click('.exc-copy', 0);
      expect(await checks(1_000)).toEqual([true, false]);
      page.click('.exc-copy', 1);
      expect(await checks(1_000)).toEqual([false, true]);
      expect(await checks(600)).toEqual([false, false]);
    });
  });

  describe('its events', () => {
    it('are names and times until the whole is read, and the first exception says itself', () => {
      const page = show('events', 'reading', { ...SPAN, eventCount: 3, events: [...SPAN.events!, { name: 'exception', at: 293 * MS }] });
      expect(page.rows()).toEqual([
        ['+8.10 ms', 'retry.scheduled', ''], ['+291.30 ms', 'exception', 'TimeoutException: The bank did not answer'], ['+293.00 ms', 'exception', '']]);
    });

    it('are all of them with their attributes; an exception says itself, and the rest of what it has', () => {
      const page = show('events', whole({ events: [RETRY, TIMEOUT] }));
      expect(page.rows()).toEqual([
        ['+8.10 ms', 'retry.scheduled', 'attempt: 1 reason: connection reset'],
        ['+291.30 ms', 'exception', 'TimeoutException: The bank did not answer exception.escaped: true']]);
      expect(page.red()).toEqual([false, true]);
    });

    it('lead from the row of an exception to its stack, and from no other', () => {
      const page = show('events', whole({ events: [RETRY, TIMEOUT] }));
      page.click('tbody tr', 0);
      expect(page.asked).toEqual([]);
      page.click('tbody tr', 1);
      expect(page.asked).toEqual(['exception']);
    });

    it('have a menu at each value: by a click, by Enter and by the space bar', () => {
      const page = show('events', whole({ events: [RETRY, { ...RETRY, attributes: { attempt: '1' } }] }));
      const pairs = [...page.root.querySelectorAll<HTMLElement>('.pair.asks')];
      expect(pairs.map(p => [page.text(p), p.getAttribute('role'), p.tabIndex])).toEqual(
        [['attempt: 1', 'button', 0], ['reason: connection reset', 'button', 0], ['attempt: 1', 'button', 0]]);
      const press = (key: string) => { const ev = new KeyboardEvent('keydown', { key, cancelable: true }); pairs[1].dispatchEvent(ev); return ev.defaultPrevented; };
      page.click('.pair.asks', 1);
      expect([press('Enter'), press(' '), press('a')]).toEqual([true, true, false]);   // the space bar does not scroll
      expect(page.values()).toEqual(Array(3).fill(['reason', 'connection reset', true]));

      // The same value stands in another row: its menu is not open.
      page.click('.pair.asks', 2);
      page.openMenu(true);
      expect(pairs.map(p => p.classList.contains('open'))).toEqual([false, false, true]);
    });

    it('have none while their text is being selected', () => {
      const page = show('events', whole({ events: [RETRY] }));
      const selection = vi.spyOn(globalThis, 'getSelection').mockReturnValue({ isCollapsed: false } as Selection);
      onTestFinished(() => selection.mockRestore());
      page.click('.pair.asks');
      expect(page.values()).toEqual([]);
    });

    it('have none in the row of an exception, which leads to its stack wherever it is clicked', () => {
      const page = show('events', whole({ events: [TIMEOUT] }));
      expect(page.root.querySelectorAll('.pair.asks, [role=button]').length).toBe(0);
      page.click('.pair', 1);
      expect([page.asked, page.values()]).toEqual([['exception'], []]);
    });

    it('say how many more there were', () => {
      expect(show('events', whole({ events: [RETRY], droppedEvents: 12, leftOutEvents: 1, droppedLinks: 5 })).notes())
        .toEqual(['12 more events were left out by the sender', '1 more event was left out']);
    });

    it('say how many there were when none of them is here', () => {
      const none = { ...SPAN, eventCount: 0, events: [], exception: undefined };
      expect(show('events', 'reading', none).state()).toBe('reading');
      TestBed.resetTestingModule();
      const page = show('events', whole({ droppedEvents: 1, leftOutEvents: 3 }), none);
      expect(page.notes()).toEqual(['1 event was left out by the sender', '3 events were left out']);
      expect(page.root.querySelector('table')).toBeNull();
    });
  });

  describe('its links', () => {
    it('are short numbers of traces that lead there', () => {
      const page = show('links', whole({ links: LINKS, droppedLinks: 1, leftOutLinks: 2, droppedEvents: 7 }));
      expect(page.rows()).toEqual([
        ['5b1f0c7a9e3d…6810', '0d9be1a7734c2f58', 'messaging.message.id: m-10441'], ['91ce77d2045b…9f04', '7ab1c3d5e9f00214', '']]);
      expect(page.notes()).toEqual(['1 more link was left out by the sender', '2 more links were left out']);
      page.click('button.link-id', 1);
      expect(page.asked).toEqual([LINKS[1]]);
      expect(page.root.querySelector('.asks')).toBeNull();   // no query asks about a link
    });

    it('say how many there were when none of them is here', () => {
      const page = show('links', whole({ droppedLinks: 7, leftOutLinks: 1, events: [RETRY] }), { ...SPAN, linkCount: 0 });
      expect(page.notes()).toEqual(['7 links were left out by the sender', '1 link was left out']);
      expect(page.root.querySelector('table')).toBeNull();
    });

    // A narrow panel lays the table out as blocks, and a table of blocks is none to a screen reader but for its roles.
    it('are a table to whoever hears it', () => {
      const page = show('links', whole({ links: LINKS }));
      const roles = (what: string) => [...page.root.querySelectorAll(what)].map(el => el.getAttribute('role'));
      expect([roles('table'), roles('thead, tbody'), roles('tr'), roles('th'), roles('td')]).toEqual(
        [['table'], Array(2).fill('rowgroup'), Array(3).fill('row'), Array(3).fill('columnheader'), Array(6).fill('cell')]);
    });

    it('are not in the brief: nothing but the wait for them', () => {
      const page = show('links', 'reading');
      expect([page.root.querySelector('table'), page.state()]).toEqual([null, 'reading']);
    });
  });

  it('stays what the brief says when the whole could not be read, and offers to read it again', () => {
    const page = show('exception', 'unread');
    expect(page.exceptions()).toEqual([['TimeoutException: The bank did not answer', '+291.30 ms', null]]);
    expect(page.state()).toBe('The rest of this span could not be read');
    page.click('.read-again');
    expect(page.asked).toEqual(['again']);
  });
});
