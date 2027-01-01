import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanDto, TraceGap, TraceRead, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * A TRACE THE SERVER DID NOT READ WHOLE SAYS SO.
 *
 * <p>A storage file that did not open took its spans with it, and the page showed what was left as the
 * trace: fewer spans, no root, or "No spans found for this trace". The server says now that it did not
 * read all, and why; the card says it over its tabs, and offers to read again when that may help. A row
 * of a TraceQL list says its count is the least.</p>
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

const RETRY = 'Some spans may be missing: a storage file did not open this time';
const DEAD  = 'Some spans may be missing: a storage file could not be read. The server log names it';
const NONE_RETRY = 'No spans found, but a storage file did not open: the trace may be in it';
const NONE_DEAD  = 'No spans found, but a storage file could not be read: the trace may be in it';
const HINT  = 'Some spans of this trace may be missing: a storage file could not be read';
const AGAIN = 'Read again';

const span = (spanId: string, parentSpanId: string, atMs: number, lastedMs: number): SpanDto => ({
  traceId: 't', spanId, parentSpanId, name: 'op ' + spanId, serviceName: 'gateway', kind: 'Internal',
  status: 'Ok', httpStatusCode: null, startTimeUnixNano: T0 + atMs * MS, durationNanos: lastedMs * MS, attributes: {},
});
const ROOT = span('r', '', 0, 500), A = span('a', 'r', 20, 400), B = span('b', 'r', 430, 2);

const row = (id: string, spanCount: number, partial?: TraceRowDto['partial']): TraceRowDto => ({
  traceId: id, spanId: 's' + id, name: 'op', serviceName: 'gateway', services: ['gateway'], status: 'Ok',
  httpMethod: '', httpPath: '', httpStatusCode: null, startTimeUnixNano: T0, durationNanos: MS, spanCount, partial,
});

describe('a trace that was not read whole', () => {
  async function boot(rows: TraceRowDto[] = []) {
    const reads: [string, Subject<TraceRead>][] = [];
    const graphs: string[] = [];
    let graph = new Subject<any>();
    const api: Partial<ApiService> = {
      streamTraceList:  () => of(
        ...rows.map(r => ({ kind: 'row', row: r }) as StreamFrame<TraceRowDto>),
        { kind: 'end', end: { complete: true, reason: 'exhausted' } } as StreamFrame<TraceRowDto>),
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         (id: string) => { const answer = new Subject<TraceRead>(); reads.push([id, answer]); return answer; },
      getTraceLogs:     () => NEVER as any,
      getServiceGraph:  () => NEVER as any,
      getFlamegraph:    (id: string) => { graphs.push(id); return graph = new Subject<any>(); },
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
    document.body.append(fixture.nativeElement);   // for a focus to be somewhere
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    const button = () => root.querySelector<HTMLButtonElement>('.read-again');
    const tabs = () => [...root.querySelectorAll<HTMLElement>('.detail-tabs .tab-btn')];
    return {
      reads, graphs,
      draw:     async (gap: TraceGap | null) => { graph.next({ root: { spanId: 'r', name: 'op r', service: 'gateway', kind: '', status: 'Ok', totalMs: 1, selfMs: 1, children: [] }, gap }); await settle(); },
      drawing:  () => graph.observed,
      loseGraph: async (word: string | null) => { graph.error({ headers: { get: () => word } }); await settle(); },
      graphSays: () => text(root.querySelector('.fg-empty, .fg-stat')),
      focus:    () => { const at = document.activeElement; return at === document.body ? 'nothing' : at!.className.split(' ')[0]; },
      words:    () => root.querySelector('.trace-detail-panel [role=status] > span'),
      open:   async (id: string) => { (fixture.componentInstance as any).openTrace(id); await settle(); },
      close:  async () => { root.querySelector<HTMLElement>('.detail-close')!.click(); await settle(); },
      answer: async (spans: SpanDto[], gap: TraceGap | null) => { const s = reads.at(-1)![1]; s.next({ spans, gap }); s.complete(); await settle(); },
      fail:   async () => { reads.at(-1)![1].error(new Error('no')); await settle(); },
      again:  async () => { button()!.focus(); button()!.click(); await settle(); },
      tab:    async (name: string) => { tabs().find(t => text(t) === name)!.click(); await settle(); },
      select: async (n: number) => { root.querySelectorAll<HTMLElement>('.wf-row')[n].click(); await settle(); },
      selected: () => text(root.querySelector('.wf-row.selected-span .wf-op')),
      /** Each line over the tabs: its words without the button's, whether it warns, and whether it has the button. */
      notes:  () => [...root.querySelectorAll('.detail-note')].map(n =>
        [text(n.querySelector('span')), n.classList.contains('gap'), !!n.querySelector('.read-again')]),
      /** What a screen reader is told as it comes: the words, without the button. */
      told:   () => [...root.querySelectorAll('.trace-detail-panel [role=status]')].map(text),
      /** The words in place of the spans, and whether the button is under them. */
      none:   () => { const p = root.querySelector('.trace-detail-panel > .panel-empty'); return p && [text(p.querySelector('span')), !!p.querySelector('.read-again')]; },
      waits:  () => !!root.querySelector('.trace-detail-panel > .panel-empty > .spin'),
      button: () => button() && { says: text(button()), busy: button()!.getAttribute('aria-busy'), turns: !!button()!.querySelector('.spin') },
      spans:  () => [...root.querySelectorAll('.wf-row .wf-op')].map(text),
      chips:  () => [...root.querySelectorAll('.detail-meta .meta-chip')].map(text),
      counts: () => [...root.querySelectorAll('.trace-row')].map(r => [...r.querySelectorAll<HTMLElement>('.span-count')].map(c => [text(c), c.title])),
    };
  }

  afterEach(() => TestBed.resetTestingModule());

  describe('for a file that did not open', () => {
    it('says so over every tab, and offers to read again', async () => {
      const page = await boot();
      await page.open('t');
      expect(page.notes()).toEqual([]);
      await page.answer([ROOT, A], 'retry');
      for (const tab of ['Timeline', 'Flamegraph', 'Details']) {
        await page.tab(tab);
        expect({ tab, notes: page.notes(), button: page.button() })
          .toEqual({ tab, notes: [[RETRY, true, true]], button: { says: AGAIN, busy: null, turns: false } });
      }
      expect(page.told()).toEqual([RETRY]);
      expect(page.chips()).toEqual(['500.00ms', '2 spans']);
    });

    it('reads it again with its spans on screen, and takes the words back when all of it came', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], 'retry');
      await page.select(1);
      await page.again();
      expect(page.reads.map(r => r[0])).toEqual(['t', 't']);
      expect(page.waits()).toBe(false);
      expect(page.spans()).toEqual(['op r', 'op a']);
      expect(page.button()).toEqual({ says: AGAIN, busy: 'true', turns: true });
      await page.again();   // one read at a time
      expect(page.reads.length).toBe(2);

      await page.answer([ROOT, A, B], null);
      expect(page.notes()).toEqual([]);
      expect(page.spans()).toEqual(['op r', 'op a', 'op b']);
      expect(page.selected()).toBe('op a');
    });

    it('has the flame graph read again with it', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], 'retry');
      await page.tab('Flamegraph');
      expect(page.graphs).toEqual(['t']);
      await page.again();
      await page.answer([ROOT, A, B], null);
      expect(page.graphs).toEqual(['t', 't']);
    });

    it('goes on saying it while it still does not open, and offers no more once the file is found damaged', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], 'retry');
      await page.again();
      await page.answer([ROOT, A], 'retry');
      expect([page.notes(), page.button()!.busy]).toEqual([[[RETRY, true, true]], null]);
      await page.again();
      await page.answer([ROOT, A], 'unreadable');
      expect(page.notes()).toEqual([[DEAD, true, false]]);
    });

    it('may be read again after a read that failed', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], 'retry');
      await page.again();
      await page.fail();
      expect([page.notes(), page.button()!.busy, page.spans()]).toEqual([[[RETRY, true, true]], null, ['op r', 'op a']]);
      await page.again();
      expect(page.reads.length).toBe(3);
    });
  });

  it('for a file that cannot be read says where to look, and has no button: reading again finds no more', async () => {
    const page = await boot();
    await page.open('t');
    await page.answer([ROOT, A], 'unreadable');
    expect(page.notes()).toEqual([[DEAD, true, false]]);
  });

  it('and came without its root says first what may be the reason for that', async () => {
    const page = await boot();
    await page.open('t');
    await page.answer([A, B], 'retry');
    expect(page.notes()).toEqual([[RETRY, true, true], ['No root span received: the trace lasted at least 412.00ms', false, false]]);
  });

  it('is not one that was, whatever was open before it', async () => {
    const page = await boot();
    await page.open('t');
    await page.answer([ROOT, A], 'unreadable');
    await page.open('u');
    expect([page.notes(), page.waits()]).toEqual([[], true]);
    await page.answer([ROOT, A], null);
    expect([page.notes(), page.button()]).toEqual([[], null]);

    // Nor when the one before it was not found, and stands closed.
    await page.open('v');
    await page.answer([], 'retry');
    await page.close();
    await page.open('w');
    expect([page.none()?.[1], page.waits()]).toEqual([false, true]);
  });

  /** The spans on screen that an answer lacks are in a file that did not open since: they are not gone. */
  describe('and has spans on screen from the read before', () => {
    const C = span('c', 'r', 440, 1), D = span('d', 'r', 442, 1), E = span('e', 'r', 444, 1);

    it('keeps them all, and says that there may be more', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A, B], null);
      await page.tab('Flamegraph');
      for (const lacking of [[ROOT, A], []]) {
        await page.open('t');   // the open trace, clicked again
        await page.answer(lacking, 'retry');
        expect([page.notes(), page.chips()]).toEqual([[[RETRY, true, true]], ['500.00ms', '3 spans']]);
      }
      expect(page.graphs).toEqual(['t']);   // with nothing new in the trace, its graph stands
      await page.tab('Timeline');
      expect(page.spans()).toEqual(['op r', 'op a', 'op b']);
    });

    it('adds to them what came, however many that is', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A, B], null);
      await page.select(1);
      await page.open('t');
      await page.answer([E, D, C], 'retry');   // as many, and none of them the same
      expect(page.spans()).toEqual(['op r', 'op a', 'op b', 'op c', 'op d', 'op e']);
      expect([page.selected(), page.notes(), page.chips()[0]]).toEqual(['op a', [[RETRY, true, true]], '500.00ms']);
    });

    it('takes the root that came late with a part of the trace', async () => {
      const page = await boot([{ ...row('t', 3), hasRoot: true }]);   // the list has its root
      await page.open('t');
      await page.answer([A, B], null);
      expect([page.reads.length, page.notes().length]).toEqual([2, 1]);
      await page.answer([ROOT], 'retry');
      expect([page.spans(), page.notes()]).toEqual([['op r', 'op a', 'op b'], [[RETRY, true, true]]]);
    });

    it('loses to a read of the whole trace those that are gone, and keeps them when all are', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A, B], 'retry');
      await page.again();
      await page.answer([ROOT, A], null);
      expect([page.spans(), page.notes()]).toEqual([['op r', 'op a'], []]);
      await page.open('t');
      await page.answer([ROOT, A], 'retry');
      await page.again();
      await page.answer([], null);   // reading it again finds no more: it is not offered
      expect([page.spans(), page.notes()]).toEqual([['op r', 'op a'], []]);
    });

    it('tells apart two that came with no id', async () => {
      const page = await boot();
      const one = { ...A, spanId: '0000000000000000' }, two = { ...B, spanId: '0000000000000000' };
      await page.open('t');
      await page.answer([ROOT, one], null);
      await page.open('t');
      await page.answer([ROOT, two], 'retry');
      expect(page.spans()).toEqual(['op r', 'op a', 'op b']);
    });
  });

  describe('and of which no span was found', () => {
    it('may be in the file that did not open: it says so, and is read again in place', async () => {
      const page = await boot();
      await page.open('t');
      expect(page.waits()).toBe(true);
      await page.answer([], 'retry');
      expect([page.none(), page.notes(), page.chips()]).toEqual([[NONE_RETRY, true], [], ['—', '0 spans']]);
      await page.again();
      expect([page.none(), page.waits(), page.button()!.turns]).toEqual([[NONE_RETRY, true], false, true]);
      await page.answer([ROOT, A], null);
      expect([page.none(), page.spans()]).toEqual([null, ['op r', 'op a']]);
    });

    it('may be in a file that cannot be read: it says so, with no button', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([], 'unreadable');
      expect(page.none()).toEqual([NONE_DEAD, false]);
      expect(page.told()).toEqual([NONE_DEAD]);
    });

    it('is not found when all was read, nor said to be anywhere when the read itself failed', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([], null);
      expect(page.none()).toEqual(['No spans found for this trace', false]);
      await page.open('u');
      await page.fail();
      expect([page.none(), page.chips()]).toEqual([['The trace could not be read', false], ['—']]);
    });

    it('may still be in that file after a read that failed, and is read again in place', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([], 'retry');
      const chips = page.chips();
      expect(chips).toEqual(['—', '0 spans']);
      await page.again();
      await page.fail();
      expect([page.none(), page.button()!.busy, page.chips()]).toEqual([[NONE_RETRY, true], null, chips]);
      await page.again();
      expect(page.reads.length).toBe(3);
    });
  });

  describe('from the keyboard and by ear', () => {
    it('leaves the focus in the card when the button goes, or on the one that came in its place', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([], 'retry');
      await page.again();
      await page.answer([ROOT], 'retry');          // another button, over the tabs now
      expect(page.focus()).toBe('read-again');
      await page.again();
      await page.answer([ROOT, A], null);
      expect([page.button(), page.focus()]).toEqual([null, 'trace-detail-panel']);
    });

    it('does not take a focus that went elsewhere meanwhile', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT], 'retry');
      await page.again();
      const other = document.querySelector<HTMLElement>('.detail-close')!;
      other.focus();
      await page.answer([ROOT, A], null);
      expect(document.activeElement).toBe(other);
    });

    it('says the same words again after a read that changed nothing', async () => {
      const page = await boot();
      await page.open('t');
      for (const spans of [[], [ROOT]]) {
        await page.answer(spans, 'retry');
        const words = page.words(), said = page.told();
        await page.again();
        expect(page.words()).toBe(words);
        await page.answer(spans, 'retry');
        expect(page.told()).toEqual(said);
        expect(page.words()).not.toBe(words);
        await page.again();
      }
    });
  });

  describe('in its flame graph alone', () => {
    it('says so while the graph is shown, and reads both again', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], null);
      await page.tab('Flamegraph');
      await page.draw('retry');
      expect(page.notes()).toEqual([[RETRY, true, true]]);
      await page.tab('Timeline');
      expect(page.notes()).toEqual([]);

      await page.tab('Flamegraph');
      await page.again();
      expect([page.reads.length, page.graphs.length]).toEqual([2, 2]);
      await page.answer([ROOT, A], null);          // the spans have nothing new; the graph is asked for all the same
      expect(page.graphs.length).toBe(3);
      await page.draw(null);
      expect(page.notes()).toEqual([]);
    });

    it('reads the graph again though the spans have nothing new, or could not be read', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], 'unreadable');
      await page.tab('Flamegraph');
      await page.draw('retry');
      expect(page.notes()).toEqual([[RETRY, true, true]]);   // what may be read again goes before what may not
      await page.again();
      await page.answer([ROOT, A], 'unreadable');
      expect(page.graphs.length).toBe(2);
      await page.draw('retry');
      await page.again();
      await page.fail();
      expect(page.graphs.length).toBe(3);
      await page.draw(null);
      expect(page.notes()).toEqual([[DEAD, true, false]]);
      await page.open('t');                                  // whole itself, it is not read for spans that came as they were
      await page.answer([ROOT, A], 'unreadable');
      expect(page.graphs.length).toBe(3);
    });

    it('stops reading the graph with its tab', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], null);
      await page.tab('Flamegraph');
      expect(page.drawing()).toBe(true);
      await page.tab('Timeline');
      expect(page.drawing()).toBe(false);
    });

    it('says why there is no graph at all', async () => {
      const page = await boot();
      await page.open('t');
      await page.answer([ROOT, A], null);
      await page.tab('Flamegraph');
      await page.loseGraph('unreadable');
      expect([page.notes(), page.graphSays()]).toEqual([[[DEAD, true, false]], 'Failed to load flamegraph']);
      await page.open('t2');                       // another trace has none of it
      await page.answer([ROOT, A], null);
      expect(page.notes()).toEqual([]);
      await page.loseGraph(null);
      expect(page.notes()).toEqual([]);
    });
  });

  describe('on the list', () => {
    it('has the least number of its spans, and why over it when a file is the reason', async () => {
      const page = await boot([row('1', 3), row('2', 3, 'retry'), row('3', 3, 'unreadable'), row('4', 100_000, 'limit')]);
      const both = (says: string, hint: string) => [[says, hint], [says, hint]];   // in either place the width gives it
      expect(page.counts()).toEqual([both('3 spans', ''), both('≥ 3 spans', HINT), both('≥ 3 spans', HINT), both('≥ 100000 spans', '')]);
    });

    it('says it of one span too, which a whole trace does not', async () => {
      const page = await boot([row('1', 1), row('2', 1, 'unreadable')]);
      expect(page.counts()).toEqual([[], [['≥ 1 spans', HINT], ['≥ 1 spans', HINT]]]);
    });
  });
});
