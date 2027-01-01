import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Observable, map, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanDto, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * A TRACE WITHOUT ITS ROOT SPAN SAYS ITS DURATION IS NOT KNOWN (#210).
 *
 * <p>A trace's duration is its root's. Of a trace whose root the list did not read the server sends
 * 0 for want of one, and the page showed "0ns", as it does for a root that did last nothing. The row
 * says now that it is not known, and why; the open trace, which has the spans, says the least it
 * lasted.</p>
 *
 * <p>Only `hasRoot: false` is that. A TraceQL row is of a span that matched, its duration that
 * span's own, and says `null`; a server older than the field says nothing. Both read as before.</p>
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
const HINT = 'The list found no root span of this trace, so its duration is not known';

function row(id: string, over: Partial<TraceRowDto>): TraceRowDto {
  return {
    traceId: id, spanId: 's' + id, name: '', serviceName: 'payments-api', services: ['payments-api'],
    status: 'Unset', httpMethod: '', httpPath: '', httpStatusCode: null,
    startTimeUnixNano: T0, durationNanos: 0, spanCount: 3, ...over,
  };
}

function span(id: string, parentSpanId: string, atMs: number, lastedMs: number): SpanDto {
  return {
    traceId: 't', spanId: id, parentSpanId, name: 'op ' + id, serviceName: 'payments-api', kind: 'Internal',
    status: 'Unset', httpStatusCode: null, startTimeUnixNano: T0 + atMs * MS, durationNanos: lastedMs * MS, attributes: {},
  };
}

/** Three spans of one trace, 412 ms from the first start to the last end; their parent was not received. */
const CUT = [span('a', 'f0f0f0f0f0f0f0f0', 0, 400), span('b', 'a', 20, 300), span('c', 'a', 400, 12)];

describe('a trace without its root span', () => {
  async function boot(rows: TraceRowDto[], spans: Observable<SpanDto[]> = NEVER) {
    const api: Partial<ApiService> = {
      streamTraceList:  () => of(
        ...rows.map(r => ({ kind: 'row', row: r }) as StreamFrame<TraceRowDto>),
        { kind: 'end', end: { complete: true, reason: 'exhausted' } } as StreamFrame<TraceRowDto>),
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         () => spans.pipe(map(read => ({ spans: read, gap: null }))),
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
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    return {
      fixture,
      /** What each row says of the duration and of the name, with the hint over either. */
      list: () => [...root.querySelectorAll('.trace-row')].map(r => ['.trace-dur', '.trace-path'].map(s => {
        const el = r.querySelector<HTMLElement>(s);
        return [text(el), el?.title ?? null, el?.classList.contains('none') ?? null];
      })),
      chip:    () => text(root.querySelector('.detail-meta .meta-chip')),
      note:    () => text(root.querySelector('.detail-note')),
      details: () => text([...root.querySelectorAll('.di-row')]
        .find(r => text(r.querySelector('.di-k')) === 'Duration')?.querySelector('.di-v')),
      ticks:   () => [...root.querySelectorAll('.wf-tick')].map(text),
      /** Clicks a tab of the open trace, and answers the one that is open then. */
      tab: async (name: string) => {
        const tabs = () => [...root.querySelectorAll<HTMLElement>('.detail-tabs .tab-btn')];
        tabs().find(t => text(t) === name)!.click();
        fixture.detectChanges();
        await fixture.whenStable();
        return text(tabs().find(t => t.classList.contains('active')));
      },
      open: async () => {
        (fixture.componentInstance as any).openTrace('t');
        fixture.detectChanges();
        await fixture.whenStable();
        fixture.detectChanges();
      },
    };
  }

  afterEach(() => TestBed.resetTestingModule());

  describe('on the list', () => {
    it('has a dash for its duration, and "No root span" where its name would be', async () => {
      const page = await boot([row('1', { hasRoot: false })]);
      expect(page.list()).toEqual([[['—', HINT, true], ['No root span', HINT, true]]]);
    });

    it('is told from a root that lasted nothing', async () => {
      const page = await boot([row('1', { hasRoot: true, name: 'lease.renewed' })]);
      expect(page.list()).toEqual([[['0ns', '', false], ['lease.renewed', '', false]]]);
    });

    it('is not a row that does not say: a TraceQL row (null), or one of an older server', async () => {
      const asked = { name: 'LoadOrder', durationNanos: 90 * MS };
      const page = await boot([
        row('1', { ...asked, hasRoot: null }), row('2', asked), row('3', { hasRoot: null }), row('4', {}),
      ]);
      const shown = [['90.00ms', '', false], ['LoadOrder', '', false]], bare = [['0ns', '', false], ['', '', false]];
      expect(page.list()).toEqual([shown, shown, bare, bare]);
    });
  });

  describe('opened', () => {
    it('lasted at least what its spans cover, and says why on every tab', async () => {
      const page = await boot([], of(CUT));
      await page.open();
      for (const tab of ['Timeline', 'Flamegraph', 'Details']) {
        expect({ tab: await page.tab(tab), chip: page.chip(), note: page.note() })
          .toEqual({ tab, chip: '≥ 412.00ms', note: 'No root span received: the trace lasted at least 412.00ms' });
      }
      expect(page.details()).toBe('≥ 412.00ms');
      // The scale is of the spans drawn under it: they do end at 412 ms.
      await page.tab('Timeline');
      expect(page.ticks()).toEqual(['0ns', '103.00ms', '206.00ms', '309.00ms', '412.00ms']);
    });

    it('is not a trace that came with its root, whichever way a root says it has no parent', async () => {
      for (const none of ['', '0000000000000000']) {
        // The root is not the first to start: a clock a little off puts it second.
        const page = await boot([], of([span('a', 'r', -2, 100), span('r', none, 0, 410)]));
        await page.open();
        await page.tab('Details');
        expect({ none, chip: page.chip(), note: page.note(), details: page.details() })
          .toEqual({ none, chip: '412.00ms', note: null, details: '412.00ms' });
        TestBed.resetTestingModule();
      }
    });

    it('is not a trace of which no span came', async () => {
      const page = await boot([], of([]));
      await page.open();
      expect(page.note()).toBeNull();
      expect(page.chip()).not.toContain('≥');
    });
  });
});
