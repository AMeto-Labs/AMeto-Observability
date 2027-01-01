import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Observable, Subject, map, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { EventDto } from '../../core/models/event.model';
import { SpanDto, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * THE OPEN TRACE SHOWS ITS OWN SPANS, AND THE ONES THAT HAVE COME SINCE.
 *
 * <p>Opening another trace left the spans of the one before it, and its read still on its way: a read
 * that failed, or one that answered late, put one trace's spans under another's id. Its logs and its
 * flame graph were read the same way. And the trace was read once: a root that came a moment later
 * was on the list, while the open trace still said that none was received.</p>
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

const row = (traceId: string, hasRoot: boolean): TraceRowDto => ({
  traceId, spanId: 's', name: hasRoot ? 'op r' : '', serviceName: 'gateway', services: ['gateway'], status: 'Ok',
  httpMethod: '', httpPath: '', httpStatusCode: null, startTimeUnixNano: T0, durationNanos: hasRoot ? 500 * MS : 0,
  spanCount: 2, hasRoot,
});
const span = (spanId: string, parentSpanId: string, atMs: number, lastedNs: number): SpanDto => ({
  traceId: 't', spanId, parentSpanId, name: 'op ' + spanId, serviceName: 'gateway', kind: 'Internal',
  status: 'Ok', httpStatusCode: null, startTimeUnixNano: T0 + atMs * MS, durationNanos: lastedNs, attributes: {},
});
const ROOT = span('r', '', 0, 500 * MS), A = span('a', 'r', 20, 400 * MS), B = span('b', 'r', 430, 2 * MS);
const node = (name: string) => ({
  spanId: name, name, service: 'gateway', kind: 'Internal', status: 'Ok', totalMs: 1, selfMs: 1, children: [],
});

describe('the open trace', () => {
  async function boot() {
    /** Every read asked for, in order: of which trace, and the answer still to be given. */
    const asked = { spans: [] as [string, Subject<SpanDto[]>][], graph: [] as [string, Subject<any>][],
                    logs: [] as [string, Subject<EventDto[]>][], windows: [] as string[][], lists: [] as Subject<StreamFrame<TraceRowDto>>[] };
    const ask = <T>(list: [string, Subject<T>][]) => (id: string): Observable<T> => {
      const answer = new Subject<T>();
      list.push([id, answer]);
      return answer;
    };
    const api: Partial<ApiService> = {
      streamTraceList:  () => { const s = new Subject<StreamFrame<TraceRowDto>>(); asked.lists.push(s); return s; },
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         (id: string) => ask(asked.spans)(id).pipe(map(spans => ({ spans, gap: null }))),
      getTraceLogs:     ((id: string, from: string, to: string) => { asked.windows.push([from, to]); return ask(asked.logs)(id); }) as any,
      getServiceGraph:  () => NEVER as any,
      getFlamegraph:    (id: string) => ask(asked.graph)(id).pipe(map(root => ({ root, gap: null }))) as any,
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
    const c = fixture.componentInstance as any;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    const click = async (el: HTMLElement) => { el.click(); await settle(); };
    const rowsOf = () => [...root.querySelectorAll<HTMLElement>('.wf-row')];
    return {
      c, asked, settle,
      answer: async <T>(read: [string, Subject<T>], value: T) => { read[1].next(value); read[1].complete(); await settle(); },
      fail:   async (read: [string, Subject<any>]) => { read[1].error(new Error('no')); await settle(); },
      /** The list comes whole, in as many pieces as there are rows. */
      list: async (rows: TraceRowDto[]) => {
        const s = asked.lists.at(-1)!;
        for (const r of rows) { s.next({ kind: 'row', row: r }); await settle(); }
        s.next({ kind: 'end', end: { complete: true, reason: 'exhausted' } });
        s.complete();
        await settle();
      },
      reload: async () => { c.loadTraces('user'); await settle(); },
      open:   async (id: string) => { c.openTrace(id); await settle(); },
      clickRow: (n: number) => click(root.querySelectorAll<HTMLElement>('.trace-row')[n]),
      tab: (name: string) => click([...root.querySelectorAll<HTMLElement>('.detail-tabs .tab-btn')].find(t => text(t) === name)!),
      select: (n: number) => click(rowsOf()[n]),
      selected: () => text(root.querySelector('.wf-row.selected-span .wf-op')),
      id:     () => text(root.querySelector('.detail-trace-id')),
      spans:  () => rowsOf().map(r => text(r.querySelector('.wf-op'))),
      note:   () => text(root.querySelector('.detail-note')),
      chip:   () => text(root.querySelector('.detail-meta .meta-chip')),
      chips:  () => [...root.querySelectorAll('.detail-meta .meta-chip')].map(text),
      ticks:  () => [...root.querySelectorAll('.wf-tick')].map(text),
      openLogs: () => click([...root.querySelectorAll<HTMLElement>('.span-tab-bar .stab')][1]),
      /** The span's Logs tab: the count on it, the words of its toolbar, the rows, and the wait. */
      logs:   () => ({ count: text(root.querySelector('.span-tab-bar .stab-count')), total: text(root.querySelector('.logs-total')),
                       rows: root.querySelectorAll('.tl-log-row').length, waits: !!root.querySelector('.logs-empty .spin') }),
      tabs:   () => [...root.querySelectorAll('.detail-tabs .tab-btn')].map(text),
      busy:   () => !!root.querySelector('.trace-detail-panel > .panel-empty .spin'),
      says:   () => text(root.querySelector('.trace-detail-panel > .panel-empty')),
      stat:   () => text(root.querySelector('.fg-stat')),
      shown:  () => ['.waterfall', 'app-flame-graph', '.detail-info-tab'].filter(s => root.querySelector(s)),
      bars:   () => [...root.querySelectorAll<HTMLElement>('.fg-bar')].map(b => b.title),
    };
  }

  afterEach(() => TestBed.resetTestingModule());

  describe('after another one', () => {
    it('has none of its spans when its own could not be read', async () => {
      const page = await boot();
      await page.open('one');
      await page.answer(page.asked.spans[0], [ROOT, A]);
      expect(page.spans()).toEqual(['op r', 'op a']);
      await page.open('two');
      expect(page.busy()).toBe(true);
      await page.fail(page.asked.spans[1]);
      expect([page.id(), page.spans(), page.note(), page.busy()]).toEqual(['two', [], null, false]);
    });

    it('does not take its late answer', async () => {
      const page = await boot();
      await page.open('one');
      await page.open('two');
      await page.answer(page.asked.spans[0], [A]);
      expect([page.busy(), page.c.traceSpans()]).toEqual([true, []]);
      await page.answer(page.asked.spans[1], [ROOT]);
      expect([page.id(), page.spans(), page.note()]).toEqual(['two', ['op r'], null]);
    });

    it('does not take its late logs, and reads its own', async () => {
      const page = await boot();
      await page.open('one');
      await page.answer(page.asked.spans[0], [ROOT]);
      page.c.openSpanLogs();
      await page.open('two');
      await page.answer(page.asked.spans[1], [ROOT]);
      await page.answer(page.asked.logs[0], [{ '@tr': 'one' } as any]);
      expect(page.c.traceLogs()).toEqual([]);
      page.c.openSpanLogs();
      expect(page.asked.logs.map(l => l[0])).toEqual(['one', 'two']);
    });

    it('closed, stays closed and empty whatever answers', async () => {
      const page = await boot();
      await page.open('one');
      page.c.closeTrace();
      await page.settle();
      await page.answer(page.asked.spans[0], [A]);
      expect([page.id(), page.c.traceSpans()]).toEqual([null, []]);
      // Read for itself when it is opened again, and not for the answer that came meanwhile.
      await page.open('one');
      expect([page.asked.spans.length, page.busy()]).toEqual([2, true]);
    });
  });

  describe('whose root came late', () => {
    it('is read again when the list has it: once, with its spans on screen and the selected one kept', async () => {
      const page = await boot();
      await page.list([row('t', false)]);
      await page.clickRow(0);
      await page.answer(page.asked.spans[0], [{ ...A }, { ...B }]);
      await page.select(1);
      expect([page.selected(), page.asked.spans.length]).toEqual(['op b', 1]);
      expect(page.note()).toContain('No root span received');

      await page.reload();
      await page.list([row('t', true), row('u', true), row('v', true)]);
      expect([page.asked.spans.length, page.busy(), page.spans()]).toEqual([2, false, ['op a', 'op b']]);
      await page.answer(page.asked.spans[1], [{ ...B }, { ...ROOT }, { ...A }]);
      expect([page.note(), page.chip(), page.spans(), page.selected()])
        .toEqual([null, '500.00ms', ['op r', 'op a', 'op b'], 'op b']);
    });

    it('is not asked for again and again when the list alone has it', async () => {
      const page = await boot();
      await page.list([row('t', false)]);
      await page.clickRow(0);
      await page.answer(page.asked.spans[0], [A]);
      for (let i = 0; i < 2; i++) {
        await page.reload();
        await page.list([row('t', true), row('u', true)]);
        if (i === 0) await page.answer(page.asked.spans[1], [A]);
      }
      expect(page.asked.spans.length).toBe(2);
      // The next trace has a read of its own to spend.
      await page.open('u');
      await page.answer(page.asked.spans[2], [A]);
      expect(page.asked.spans.map(s => s[0])).toEqual(['t', 't', 'u', 'u']);
    });

    it('is asked for again after a read that failed, and keeps what it has', async () => {
      const page = await boot();
      await page.list([row('t', false)]);
      await page.clickRow(0);
      await page.answer(page.asked.spans[0], [A]);
      await page.reload();
      await page.list([row('t', true)]);
      await page.fail(page.asked.spans[1]);
      expect([page.spans(), page.busy()]).toEqual([['op a'], false]);
      await page.reload();
      await page.list([row('t', true)]);
      expect(page.asked.spans.length).toBe(3);
    });

    it('is left alone while the list has no root either, or the trace has its own', async () => {
      const page = await boot();
      await page.list([row('t', false), row('u', true)]);
      await page.clickRow(0);
      await page.answer(page.asked.spans[0], [A]);
      await page.reload();
      await page.list([row('t', false), row('u', true)]);
      expect(page.asked.spans.length).toBe(1);
      await page.clickRow(1);
      await page.answer(page.asked.spans[1], [ROOT, A]);
      await page.reload();
      await page.list([row('t', false), row('u', true)]);
      expect(page.asked.spans.length).toBe(2);
    });
  });

  describe('clicked on again', () => {
    it('is read again, its spans staying until the new ones come', async () => {
      const page = await boot();
      await page.list([row('t', false)]);
      await page.clickRow(0);
      await page.clickRow(0);
      expect(page.asked.spans.length).toBe(1);          // the first read is still on its way
      await page.answer(page.asked.spans[0], [A]);
      await page.clickRow(0);
      expect([page.asked.spans.length, page.busy(), page.spans()]).toEqual([2, false, ['op a']]);
      await page.answer(page.asked.spans[1], []);
      expect(page.spans()).toEqual(['op a']);           // nothing came: what was read stands
      await page.clickRow(0);
      await page.answer(page.asked.spans[2], [A, ROOT]);
      expect([page.spans(), page.note()]).toEqual([['op r', 'op a'], null]);
    });

    it('is read as for the first time when it has no spans to show', async () => {
      const page = await boot();
      await page.open('t');
      await page.fail(page.asked.spans[0]);
      await page.open('t');
      expect([page.asked.spans.length, page.busy()]).toEqual([2, true]);
    });

    it('has its flame graph read again as well, and the one on its way dropped', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], [A]);
      await page.tab('Flamegraph');
      await page.open('t');
      await page.answer(page.asked.spans[1], [ROOT, A]);
      expect(page.asked.graph.map(g => g[0])).toEqual(['t', 't']);
      await page.answer(page.asked.graph[0], node('old'));
      expect(page.bars()).toEqual([]);
      await page.answer(page.asked.graph[1], node('new'));
      expect(page.bars()).toEqual(['new · 1.00ms']);
    });
  });

  describe('read again, has its logs read again', () => {
    const log = (sp: string) => ({ '@t': '2023-11-14T22:13:20Z', '@mt': 'm', '@tr': 't', '@sp': sp } as any as EventDto);
    const opened = async () => {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], [{ ...A }]);
      await page.select(0);
      return page;
    };

    it('over the time its spans cover now, the old ones staying until they come', async () => {
      const page = await opened();
      await page.openLogs();
      await page.answer(page.asked.logs[0], [log('a')]);
      expect(page.logs()).toEqual({ count: '1', total: '1 / 1 logs', rows: 1, waits: false });
      page.c.onlyThisSpan.set(true);
      await page.open('t');
      expect(page.asked.logs.length).toBe(1);           // not before its spans are there
      await page.answer(page.asked.spans[1], [{ ...ROOT }, { ...A }]);
      expect(page.asked.windows.map(w => w.map(t => (Date.parse(t) * MS - T0) / MS))).toEqual([[20 - 600_000, 420 + 600_000], [-60_000, 500 + 60_000]]);
      expect(page.logs()).toEqual({ count: '1', total: '1 / 1 logs', rows: 1, waits: false });
      await page.answer(page.asked.logs[1], [log('r'), log('a'), log('a')]);
      expect(page.logs()).toEqual({ count: '2', total: '2 / 3 logs', rows: 2, waits: false });
    });

    it('over the time a span was sent with too, when its sender was ahead and the server moved it', async () => {
      const page = await boot();
      await page.open('t');
      const moved = { ...A, attributes: { 'ameto.start_clamped': new Date(T0 / MS + 5 * 3_600_000 + 20).toISOString().replace('Z', '000007Z') } };
      await page.answer(page.asked.spans[0], [{ ...ROOT }, moved]);
      await page.select(1);
      await page.openLogs();
      expect(page.asked.windows.map(w => w.map(t => (Date.parse(t) * MS - T0) / MS))).toEqual([[-60_000, 5 * 3_600_000 + 420 + 60_000]]);
    });

    it('over the time of its spans when a sender has an attribute of that name with no time in it', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], [{ ...ROOT, attributes: { 'ameto.start_clamped': 5 as any } }, { ...A, attributes: { 'ameto.start_clamped': 'yes' } }]);
      await page.select(1);
      await page.openLogs();
      expect(page.asked.windows.map(w => w.map(t => (Date.parse(t) * MS - T0) / MS))).toEqual([[-60_000, 500 + 60_000]]);
    });

    it('when they were still on their way, which is dropped', async () => {
      const page = await opened();
      await page.openLogs();
      expect(page.logs().waits).toBe(true);
      await page.open('t');
      await page.answer(page.asked.spans[1], [{ ...ROOT }, { ...A }]);
      expect([page.asked.logs.length, page.logs().waits]).toEqual([2, true]);
      await page.answer(page.asked.logs[0], [log('a')]);
      expect(page.logs().rows).toBe(0);
      await page.answer(page.asked.logs[1], [log('r'), log('a')]);
      expect(page.logs()).toEqual({ count: '1', total: '2 / 2 logs', rows: 2, waits: false });
    });

    it('when the tab is opened next, if they could not be', async () => {
      const page = await opened();
      await page.openLogs();
      await page.answer(page.asked.logs[0], [log('a')]);
      await page.open('t');
      await page.answer(page.asked.spans[1], [{ ...ROOT }, { ...A }]);
      await page.fail(page.asked.logs[1]);
      expect(page.logs()).toMatchObject({ count: '1', rows: 1, waits: false });   // those read before, and the words over them
      await page.openLogs();
      await page.answer(page.asked.logs[2], [log('a'), log('a')]);
      expect(page.logs()).toMatchObject({ count: '2', rows: 2 });
    });

    it('only when somebody asked for them, and spans came', async () => {
      const page = await opened();
      await page.open('t');
      await page.answer(page.asked.spans[1], [{ ...A }]);
      expect(page.asked.logs.length).toBe(0);
      await page.openLogs();
      await page.openLogs();                            // the tab clicked again, while they come and after
      await page.answer(page.asked.logs[0], [log('a')]);
      await page.openLogs();
      expect(page.asked.logs.length).toBe(1);
      await page.open('t');
      await page.answer(page.asked.spans[2], []);
      await page.open('t');
      await page.fail(page.asked.spans[3]);
      expect([page.asked.logs.length, page.logs().count]).toEqual([1, '1']);
    });
  });

  describe('with no spans to show', () => {
    const EVERY = ['Timeline', 'Flamegraph', 'Details', 'Logs'];

    it('says that none were found, on every tab, and no duration: it was 1ns over an empty scale', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], []);
      for (const tab of EVERY) {
        await page.tab(tab);
        expect({ tab, says: page.says(), chips: page.chips(), shown: page.shown() })
          .toEqual({ tab, says: 'No spans found for this trace', chips: ['—', '0 spans'], shown: [] });
      }
      expect([page.tabs(), page.asked.graph.length, page.asked.logs.length]).toEqual([EVERY, 0, 0]);
    });

    it('says that it could not be read, and not that it has 0 spans', async () => {
      const page = await boot();
      await page.open('t');
      await page.fail(page.asked.spans[0]);
      for (const tab of EVERY) {
        await page.tab(tab);
        expect({ tab, says: page.says(), chips: page.chips(), shown: page.shown() })
          .toEqual({ tab, says: 'The trace could not be read', chips: ['—'], shown: [] });
      }
      // Read again by a click, it has them after all, or has none.
      await page.open('t');
      await page.answer(page.asked.spans[1], []);
      expect([page.says(), page.chips()]).toEqual(['No spans found for this trace', ['—', '0 spans']]);
      await page.tab('Timeline');
      await page.open('t');
      await page.answer(page.asked.spans[2], [ROOT]);
      expect([page.says(), page.chips(), page.shown()]).toEqual([null, ['500.00ms', '1 spans'], ['.waterfall']]);
    });

    it('does not say so of the next trace, nor of one whose spans are on screen when a read fails', async () => {
      const page = await boot();
      await page.open('one');
      await page.fail(page.asked.spans[0]);
      await page.open('two');
      await page.answer(page.asked.spans[1], []);
      expect(page.says()).toBe('No spans found for this trace');
      await page.open('three');
      await page.answer(page.asked.spans[2], [ROOT]);
      await page.open('three');
      await page.fail(page.asked.spans[3]);
      expect([page.says(), page.chips(), page.spans()]).toEqual([null, ['500.00ms', '1 spans'], ['op r']]);
    });
  });

  it('without its root, says the same of how long it lasted on its card and on its flame graph', async () => {
    const page = await boot();
    await page.open('t');
    await page.answer(page.asked.spans[0], [span('a', 'x', 0, 240 * MS), span('b', 'x', 262, 150_006_900)]);
    await page.tab('Flamegraph');
    await page.answer(page.asked.graph[0], { ...node(''), totalMs: 412.006, noRoot: true, children: [node('a'), node('b')] });
    expect([page.chip(), page.stat(), page.bars()[0]]).toEqual(['≥ 412.00ms', '2 spans · ≥ 412.00ms', 'No root span · ≥ 412.00ms']);
  });

  it('has the figure of its card at the end of its scale, with its root and without', async () => {
    for (const [parent, chip, ticks] of [
      ['x', '≥ 412.00ms', ['0ns', '103.00ms', '206.00ms', '309.00ms', '412.00ms']],
      ['', '412.01ms', ['0ns', '103.00ms', '206.00ms', '309.00ms', '412.01ms']],
    ] as const) {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], [span('a', parent, 0, 412_006_000)]);
      expect([page.chip(), page.ticks()]).toEqual([chip, ticks]);
      TestBed.resetTestingModule();
    }
  });

  describe('without its root, lasted at least', () => {
    const least = async (...spans: SpanDto[]) => {
      const page = await boot();
      await page.open('t');
      await page.answer(page.asked.spans[0], spans);
      const said = [page.chip(), page.note()!.split('at least ')[1]];
      TestBed.resetTestingModule();
      return said;
    };

    // 412.01ms is of one span, whole: a start is a number only to the nearest 256 ns, and the end
    // reckoned from it was 16 ns short of that.
    it('no more than its spans cover: the last digit is cut, not rounded', async () => {
      for (const [nanos, shown] of [
        [412_006_000, '412.00ms'], [412_009_999, '412.00ms'], [412_010_000, '412.01ms'], [999_999_999, '999.99ms'],
        [1_234_999_999, '1.234s'], [999_999, '999µs'], [1_000, '1µs'], [999, '999ns'],
      ] as const) expect([nanos, ...await least(span('a', 'x', 0, nanos))]).toEqual([nanos, '≥ ' + shown, shown]);
    });
  });

  it('with its root, has its duration rounded as before', async () => {
    const page = await boot();
    await page.open('t');
    await page.answer(page.asked.spans[0], [span('r', '', 0, 412_006_000)]);
    expect(page.chip()).toBe('412.01ms');
  });
});
