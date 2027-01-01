import { Location } from '@angular/common';
import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Subject, map, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { ViewportService } from '../../core/services/viewport.service';
import { ViewPermission } from '../../core/models/auth.model';
import { EventDto } from '../../core/models/event.model';
import { SpanDto, TraceGap } from '../../core/models/span.model';

/**
 * THE LOGS TAB OF AN OPEN TRACE: all its logs, with no span chosen first.
 *
 * <p>One read serves it and the Logs tab of a span. What is pinned here is when that read is made, what is said in place of
 * the logs, the way from a log to its span, and that whoever may not read logs has neither tab and sends no request. What
 * a read over new spans does to the logs on screen is in traces.open-trace.spec.ts.</p>
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

const T0 = Date.UTC(2026, 11, 26, 11, 5, 5) * 1_000_000;
const MS = 1_000_000;

const span = (spanId: string, parentSpanId: string, atMs: number, lastedMs: number, more: Partial<SpanDto> = {}): SpanDto => ({
  traceId: 't', spanId, parentSpanId, name: 'op ' + spanId, serviceName: 'svc ' + spanId, kind: 'Internal',
  status: 'Ok', httpStatusCode: null, startTimeUnixNano: T0 + atMs * MS, durationNanos: lastedMs * MS, attributes: {}, ...more,
});
const ROOT = span('r', '', 0, 1), A = span('a', 'r', 0, 1), B = span('b', 'r', 0, 1);
const log = (sp: string | undefined, text = 'm'): EventDto =>
  ({ id: text, '@t': '2026-12-26T11:05:05Z', '@l': 'Information', '@mt': text, '@tr': 't', '@sp': sp });

describe('the logs of an open trace', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function boot({ scopes = 15, address = {} as Record<string, string>, phone = false } = {}) {
    const spans: Subject<SpanDto[]>[] = [], logs: Subject<EventDto[]>[] = [], asked: unknown[][] = [];
    let gap: TraceGap | null = null;
    const next = <T>(list: Subject<T>[]) => { const s = new Subject<T>(); list.push(s); return s; };
    const api: Partial<ApiService> = {
      streamTraceList:  () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getTrace:         () => next(spans).pipe(map(s => ({ spans: s, gap }))),
      getTraceLogs:     (...args: unknown[]) => { asked.push(args); return next(logs); },
      getFlamegraph:    () => NEVER as any,
    };
    const perms = signal(scopes);
    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: computed(() => false), can: (p: number) => (perms() & p) === p } },
        { provide: ViewportService, useValue: { phone: signal(phone), tablet: signal(false), coarse: signal(false) } },
        provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(address) } } },
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate');
    const fixture = TestBed.createComponent(TracesComponent);
    const c = fixture.componentInstance as any;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    const all = (selector: string) => [...root.querySelectorAll<HTMLElement>(selector)];
    const click = async (el: HTMLElement | null | undefined) => { el!.click(); await settle(); };
    const named = (selector: string, name: string) => all(selector).find(t => text(t)!.startsWith(name));
    return {
      c, root, all, asked, logs, navigate, text, click, settle,
      /** The role or the scopes of the user are changed, and the page has heard of it. */
      nowMay: async (mask: number) => { perms.set(mask); await settle(); },
      open: async (id = 't', read: SpanDto[] | null = [ROOT, A, B]) => {
        c.openTrace(id);
        await settle();
        if (read) { spans.at(-1)!.next(read); await settle(); }
      },
      spansCome: async (read: SpanDto[], lacks: TraceGap | null = null) => { gap = lacks; spans.at(-1)!.next(read); await settle(); },
      come: async (...list: EventDto[]) => { logs.at(-1)!.next(list); logs.at(-1)!.complete(); await settle(); },
      fail: async () => { logs.at(-1)!.error(new Error('no')); await settle(); },
      tab:     (name: string) => click(named('.detail-tabs .tab-btn', name)),
      spanTab: (name: string) => click(named('.span-tab-bar .stab', name)),
      select:  (n: number) => click(all('.wf-row')[n]),
      again:   () => click(root.querySelector<HTMLElement>('app-trace-logs .read-again')),
      tabs:    () => all('.detail-tabs .tab-btn').map(text),
      active:  () => text(root.querySelector('.detail-tabs .tab-btn.active')),
      says:    () => text(root.querySelector('app-trace-logs .logs-empty > span')),
      note:    () => text(root.querySelector('app-trace-logs .logs-note > span')),
      rows:    () => all('app-trace-logs .tl-log').map(r => [text(r.querySelector('.ev-msg')), text(r.querySelector('.log-span'))]),
      marked:  () => all('app-trace-logs .tl-log--match .ev-msg').map(text),
      link:    () => root.querySelector<HTMLAnchorElement>('.detail-tabs .logs-link'),
      dtab:    () => (navigate.mock.calls.at(-1)?.[1]?.queryParams as Record<string, unknown>)?.['dtab'],
    };
  }

  it('are read when the tab is opened and not with the trace, all of them, with their number on it', async () => {
    const page = await boot();
    await page.open();
    expect([page.tabs(), page.asked.length]).toEqual([['Timeline', 'Flamegraph', 'Details', 'Logs'], 0]);
    await page.tab('Logs');
    expect([page.asked.length, page.says(), page.tabs().at(-1)]).toEqual([1, 'Loading logs…', 'Logs']);
    await page.come(log('a', 'one'), log('b', 'two'), log('a', 'three'));
    expect([page.rows(), page.tabs().at(-1)]).toEqual([[['one', 'op a'], ['two', 'op b'], ['three', 'op a']], 'Logs 3']);
    expect([page.dtab(), page.active()]).toEqual(['logs', 'Logs 3']);
  });

  it('are read once for both tabs, whichever is opened first, and the span narrows its own alone', async () => {
    const page = await boot();
    await page.open();
    await page.select(1);
    await page.spanTab('Logs');
    await page.come(log('a', 'one'), log('b', 'two'));
    await page.click(page.root.querySelector<HTMLElement>('.logs-toggle input'));
    expect(page.rows()).toEqual([['one', null]]);
    await page.tab('Logs');
    expect([page.asked.length, page.rows(), page.marked()]).toEqual([1, [['one', 'op a'], ['two', 'op b']], ['one']]);
  });

  it('are those of the next trace once its spans have come, while the tab stays open', async () => {
    const page = await boot();
    await page.open();
    await page.tab('Logs');
    await page.come(log('a', 'one'));
    await page.open('u', null);
    expect([page.asked.length, page.rows()]).toEqual([1, []]);
    await page.spansCome([ROOT]);
    expect([page.asked.map(a => a[0]), page.says(), page.tabs().at(-1)]).toEqual([['t', 'u'], 'Loading logs…', 'Logs']);
  });

  it('are brought up to date by a trace clicked again, also when it lacks some spans and none are new', async () => {
    const page = await boot();
    await page.open('t', [ROOT, A]);
    await page.tab('Logs');
    await page.come(log('a', 'one'));
    await page.open('t', null);
    await page.spansCome([ROOT, A], 'retry');
    expect([page.asked.length, page.rows().length]).toEqual([2, 1]);
    await page.come(log('a', 'one'), log('a', 'two'));
    expect(page.rows().length).toBe(2);
  });

  it('are on screen after a reload of the address that has the tab', async () => {
    const page = await boot({ address: { trace: 't', dtab: 'logs' } });
    await page.spansCome([ROOT, A]);
    expect([page.active(), page.asked.length]).toEqual(['Logs', 1]);
    await page.come(log('a', 'one'));
    expect(page.rows()).toEqual([['one', 'op a']]);
  });

  describe('looked for around its spans', () => {
    const minutes = (asked: unknown[]) => [asked[1], asked[2]].map(t => (Date.parse(t as string) - T0 / MS) / 60_000);

    it('a minute before the first and after the last, however short the trace was', async () => {
      const page = await boot();
      await page.open('t', [ROOT, A]);
      await page.tab('Logs');
      expect(minutes(page.asked[0])).toEqual([-1, 1 + 1 / 60_000]);
    });

    it('ten when its root was not received: how long it went on is not known', async () => {
      const page = await boot();
      await page.open('t', [A]);
      await page.tab('Logs');
      expect(minutes(page.asked[0])).toEqual([-10, 10 + 1 / 60_000]);
    });
  });

  it('have a link to the Logs page with the same filter, and a window of minutes that holds all of theirs', async () => {
    const page = await boot();
    await page.open();
    expect(page.link()).toBeNull();
    await page.tab('Logs');
    const at = new URL(page.link()!.href);
    const day = (ms: number) => { const d = new Date(ms), p = (n: number) => String(n).padStart(2, '0');
                                  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`; };
    expect([at.pathname, Object.fromEntries(at.searchParams)]).toEqual(['/events', {
      filter: "@tr = 't'", preset: 'custom', from: day(T0 / MS - 60_000), to: day(T0 / MS + 60_000),
    }]);
  });

  describe('when there are more than are shown', () => {
    it('say so, and the number has a plus', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      expect(page.asked[0][3]).toBe(2001);
      page.c.traceLogs.set([log('a', 'one')]);
      page.c.traceLogsCut.set(true);
      page.c.logsOutcome.set('read');
      await page.settle();
      expect([page.tabs().at(-1), page.note()]).toEqual(['Logs 1+', 'Only the first 2000 logs are shown. Open in Logs has them all']);
      expect(page.root.querySelector<HTMLAnchorElement>('.logs-note a')!.href).toBe(page.link()!.href);
    });

    it('say so over a span that has none among them as well: it may have some of the others', async () => {
      const page = await boot();
      await page.open();
      await page.select(1);
      await page.spanTab('Logs');
      await page.come(log('b', 'two'));
      page.c.traceLogsCut.set(true);
      await page.click(page.root.querySelector<HTMLElement>('.logs-toggle input'));
      expect([page.says(), page.note()]).toEqual(['No logs for this span', 'Only the first 2000 logs are shown. Open in Logs has them all']);
    });

    it('are the first 2000; exactly so many are all there are', async () => {
      const page = await boot();
      await page.open();
      // On no tab of theirs, so that the test draws no row of them.
      const read = (n: number) => {
        page.c.readLogs();
        page.logs.at(-1)!.next(Array.from({ length: n }, (_, i) => log('a', String(i))));
        return [page.c.traceLogs().length, page.c.traceLogs().at(-1).id, page.c.traceLogsCut()];
      };
      expect(read(2001)).toEqual([2000, '1999', true]);
      expect(read(2000)).toEqual([2000, '1999', false]);
    });
  });

  describe('when there are none to show', () => {
    it('say that there are none, and are read again by the button', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.come();
      expect([page.says(), page.tabs().at(-1)]).toEqual(['No logs for this trace', 'Logs']);
      await page.again();
      await page.again();                                 // while they come
      expect(page.asked.length).toBe(2);
      await page.come(log('a', 'late'));
      expect(page.rows()).toEqual([['late', 'op a']]);
    });

    it('say that they could not be read, on both tabs: it was «No logs» there', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.fail();
      expect(page.says()).toBe('The logs could not be read');
      await page.tab('Timeline');
      await page.select(1);
      await page.spanTab('Logs');
      expect([page.asked.length, page.says()]).toEqual([2, 'The logs could not be read']);   // opened, it reads them again
      await page.fail();
      expect(page.says()).toBe('The logs could not be read');
      await page.again();
      await page.come(log('a', 'one'));
      expect(page.rows()).toEqual([['one', null]]);
    });

    it('stay as they were when the next read fails, and say so', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.come(log('a', 'one'));
      await page.open();
      await page.fail();
      expect([page.note(), page.rows(), page.tabs().at(-1)])
        .toEqual(['The logs could not be read again: newer ones may be missing', [['one', 'op a']], 'Logs 1']);
      await page.again();
      await page.come(log('a', 'one'), log('b', 'two'));
      expect([page.note(), page.rows().length]).toEqual([null, 2]);
    });
  });

  describe('lead to the span that wrote them', () => {
    it('which is open on the timeline then, and stays open when it was', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.come(log('a', 'one'), log('b', 'two'));
      for (const turn of ['opened', 'kept open']) {
        await page.click(page.all('button.log-span')[1]);
        expect([turn, page.active(), page.dtab(), page.text(page.root.querySelector('.wf-row.selected-span .wf-op')), !!page.root.querySelector('.span-detail')])
          .toEqual([turn, 'Timeline', null, 'op b', true]);
        await page.tab('Logs');
        expect(page.marked()).toEqual(['two']);
      }
    });

    it('whose row has the focus: the button that led there is gone', async () => {
      const page = await boot();
      document.body.append(page.root);
      try {
        await page.open();
        await page.tab('Logs');
        await page.come(log('b', 'two'));
        const button = page.root.querySelector<HTMLElement>('button.log-span')!;
        button.focus();
        await page.click(button);
        expect([button.isConnected, document.activeElement?.querySelector('.wf-op')?.textContent]).toEqual([false, 'op b']);
      } finally {
        page.root.remove();
      }
    });

    it('brought into sight', async () => {
      const seen: [string | null, unknown][] = [];
      (HTMLElement.prototype as any).scrollIntoView = function (this: HTMLElement, how: unknown) { seen.push([this.querySelector('.wf-op')?.textContent ?? null, how]); };
      try {
        const page = await boot();
        await page.open();
        await page.tab('Logs');
        await page.come(log('b', 'two'));
        await page.click(page.root.querySelector<HTMLElement>('button.log-span'));
        expect(seen).toEqual([['op b', { block: 'nearest' }]]);
      } finally {
        delete (HTMLElement.prototype as any).scrollIntoView;
      }
    });

    it('unless it was not received, or the log names none', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.come(log('gone', 'one'), log(undefined, 'two'));
      expect([page.rows(), page.all('button.log-span').length]).toEqual([[['one', 'not received'], ['two', '—']], 0]);
    });
  });

  it('open in the window of a log, which Escape closes before the mark of the span', async () => {
    const page = await boot();
    await page.open();
    await page.select(1);
    await page.tab('Logs');
    await page.come(log('a', 'one'));
    page.c.logModalEvent.set(log('a', 'one'));
    page.c.onEscape();
    expect(page.c.selectedSpan()?.spanId).toBe('a');
    page.c.logModalEvent.set(null);
    page.c.onEscape();
    await page.settle();
    expect([page.c.selectedSpan(), page.active(), page.marked()]).toEqual([null, 'Logs 1', []]);
  });

  it('on a phone have the name of their span over them, once for those that follow each other', async () => {
    const page = await boot({ phone: true });
    await page.open();
    await page.tab('Logs');
    await page.come(log('a', '1'), log('a', '2'), log('b', '3'), log('gone', '4'), log('lost', '5'), log('a', '6'));
    const list = page.all('.span-head, .tl-log').map(e => e.classList.contains('tl-log') ? page.text(e.querySelector('.ev-msg')) : `[${page.text(e)}]`);
    expect(list).toEqual(['[op a]', '1', '2', '[op b]', '3', '[The span of this log was not received]', '4', '5', '[op a]', '6']);
    expect([page.all('.log-span').length, page.all('.logs-head').length, page.all('.ev-phone').length]).toEqual([0, 0, 6]);
    await page.click(page.all('button.span-head')[1]);
    expect([page.active(), page.c.selectedSpan().spanId]).toEqual(['Timeline', 'b']);
  });

  describe('are found by a value of a span', () => {
    /** The items of the menu of a tag and of the service, and the group over the last ones. */
    const menus = async (page: Awaited<ReturnType<typeof boot>>) => {
      await page.open('t', [ROOT, { ...A, attributes: { region: 'north' } }]);
      await page.select(1);
      const items = [];
      for (const button of ['.tags-table .tag-menu-btn', '.tag-menu-btn']) {
        await page.click(page.root.querySelector<HTMLElement>(button));
        items.push([page.all('app-property-menu .pm-section').map(page.text).includes('Open'), page.all('app-property-menu .pm-item').map(page.text).includes('Find in logs')]);
      }
      return items;
    };

    it('from its menu, on the Logs page', async () => {
      const page = await boot();
      expect(await menus(page)).toEqual([[true, true], [true, true]]);
      await page.click(page.all('app-property-menu .pm-item').find(i => page.text(i) === 'Find in logs'));
      expect(page.navigate.mock.calls.at(-1)).toEqual([['/events'], { queryParams: { filter: "['service.name'] = 'svc a'" } }]);
    });

    it('only by those who may read them: for anyone else the menu has the rest', async () => {
      const page = await boot({ scopes: ViewPermission.Traces });
      expect(await menus(page)).toEqual([[false, false], [false, false]]);
      expect(page.all('app-property-menu .pm-section').length).toBeGreaterThan(0);
    });
  });

  describe('for whoever may not read logs', () => {
    const scopes = ViewPermission.Traces | ViewPermission.Metrics;

    it('have no tab, of the trace or of a span, and no request', async () => {
      const page = await boot({ scopes });
      await page.open();
      await page.select(1);
      expect([page.tabs(), page.all('.span-tab-bar .stab').map(page.text)]).toEqual([['Timeline', 'Flamegraph', 'Details'], ['Tags (0)']]);
      await page.open();
      page.c.readLogsAgain();
      expect(page.asked).toEqual([]);
    });

    it('give way to the timeline, and the next trace has none either, when the scope is taken away with the tab open', async () => {
      const page = await boot();
      await page.open();
      await page.tab('Logs');
      await page.come(log('a', 'one'));
      await page.nowMay(scopes);
      expect([page.tabs().length, page.active(), page.dtab(), page.all('.wf-row').length, page.all('app-trace-logs').length]).toEqual([3, 'Timeline', null, 3, 0]);
      await page.open('u');
      expect([page.active(), page.asked.length]).toEqual(['Timeline', 1]);
      // Given back, they are read anew.
      await page.nowMay(15);
      await page.tab('Logs');
      expect([page.says(), page.asked.length]).toEqual(['Loading logs…', 2]);
    });

    for (const [first, failed] of [['Tags (0)', {}], ['Exception', { status: 'Error', exception: { type: 'E', message: 'm' } }]] as [string, Partial<SpanDto>][])
      it(`give way to the first tab of a span, which is ${first}`, async () => {
        const page = await boot();
        await page.open('t', [ROOT, { ...A, ...failed }]);
        await page.select(1);
        await page.spanTab('Logs');
        await page.come(log('a', 'one'));
        await page.nowMay(scopes);
        expect([page.text(page.root.querySelector('.stab.active')), page.all('app-trace-logs').length]).toEqual([first, 0]);
      });

    it('have no window of a log left open', async () => {
      const page = await boot();
      await page.open();
      page.c.logModalEvent.set(log('a', 'one'));
      await page.nowMay(scopes);
      expect(page.c.logModalEvent()).toBeNull();
    });

    it('are not asked for by an address that has the tab: it opens on the timeline', async () => {
      const page = await boot({ scopes, address: { trace: 't', dtab: 'logs' } });
      await page.spansCome([ROOT, A]);
      expect([page.active(), page.all('.wf-row').length, page.asked]).toEqual(['Timeline', 2, []]);
    });
  });
});
