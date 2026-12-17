import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Observable, Subscriber, of } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanQueryParams, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * A DURATION BOUND THAT IS NO NUMBER STOPS THE SEARCH, AND THE PAGE SAYS SO.
 *
 * <p>A number field hands text like "5e" over as '', which the model reads as no bound: the search
 * ran without it and nothing was said. Only the field knows (validity.badInput).</p>
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

type Bound = 'Min ms' | 'Max ms';
const ROW: TraceRowDto = {
  traceId: 't1', spanId: 'a', name: 'GET /orders', serviceName: 'api', services: ['api'], status: 'Ok', httpMethod: 'GET',
  httpPath: '/orders', httpStatusCode: 200, startTimeUnixNano: 1_700_000_000_000_000_000, durationNanos: 5_000_000, spanCount: 1, hasRoot: true,
};
const words = (bound: Bound) => `${bound} is not a number, so the search did not run: write it as 250, 0.5 or 1e-3`;

describe('a duration bound that is no number', () => {
  let asked: SpanQueryParams[];
  let recorded: string[];
  let open: Subscriber<StreamFrame<TraceRowDto>>[];

  async function boot() {
    asked = [];
    recorded = [];
    open = [];
    const api: Partial<ApiService> = {
      streamTraceList: ((p: SpanQueryParams) => {
        asked.push(p);
        return new Observable<StreamFrame<TraceRowDto>>(s => { open.push(s); });
      }) as any,
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     ((query: string) => { recorded.push(query); return NEVER; }) as any,
      getServiceGraph:  () => NEVER as any,
    };
    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(true) } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    const click = async (text: string) => {
      [...el.querySelectorAll('button')].find(b => b.textContent!.trim() === text)!.click();
      await settle();
    };
    const said = () => [...el.querySelectorAll('.tql-error')].map(e => e.textContent!.trim());
    const red  = () => [...el.querySelectorAll<HTMLInputElement>('.dur-input.bad')].map(f => f.placeholder);
    return { fixture, c: fixture.componentInstance as any, el, settle, click, said, red,
             min: field(fixture, 'Min ms', settle), max: field(fixture, 'Max ms', settle) };
  }

  /** A number field as a browser has it, which jsdom has not: text that is no number reads as ''. */
  function field(fixture: ComponentFixture<unknown>, placeholder: Bound, settle: () => Promise<void>) {
    const input = (fixture.nativeElement as HTMLElement).querySelector<HTMLInputElement>(`input[placeholder="${placeholder}"]`)!;
    let text = '';
    const number = () => text !== '' && Number.isFinite(+text);
    Object.defineProperty(input, 'value', { configurable: true, get: () => number() ? text : '', set: v => { text = `${v ?? ''}`; } });
    Object.defineProperty(input, 'validity', { configurable: true, get: () => ({ badInput: text !== '' && !number() }) });
    return {
      input,
      text:  () => text,
      type:  async (t: string) => { text = t; input.dispatchEvent(new Event('input', { bubbles: true })); await settle(); },
      enter: async () => { input.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', bubbles: true })); await settle(); },
    };
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('stops the search on Enter, with its field red and the reason under the bar', async () => {
    for (const bound of ['Min ms', 'Max ms'] as const) {
      const page = await boot();
      const typed = bound === 'Min ms' ? page.min : page.max;
      page.c.filterService = 'checkout';
      await typed.type('5e');
      expect([page.said(), page.red()]).toEqual([[], []]);

      const before = asked.length;
      await typed.enter();
      expect({ bound, asked: asked.length - before, recorded }).toEqual({ bound, asked: 0, recorded: [] });
      expect([page.said(), page.red(), typed.text()]).toEqual([[words(bound)], [bound], '5e']);
      TestBed.resetTestingModule();
    }
  });

  it('says it until the field is typed in, and then the search runs', async () => {
    const page = await boot();
    await page.min.type('5e');
    await page.click('Apply');
    expect(page.said()).toEqual([words('Min ms')]);

    await page.min.type('5e2');
    expect([page.said(), page.red()]).toEqual([[], []]);
    const before = asked.length;
    await page.min.enter();
    expect([asked.length - before, asked.at(-1)!.minDurationMs]).toEqual([1, 500]);
  });

  it('stops a range chip\'s search too, and the rows stay the last search\'s', async () => {
    const page = await boot();
    open.at(-1)!.next({ kind: 'row', row: ROW });
    open.at(-1)!.next({ kind: 'end', end: { complete: true, reason: 'exhausted' } });
    open.at(-1)!.complete();
    await page.settle();
    await page.max.type('-');
    const before = asked.length;
    await page.click('6h');
    expect([asked.length - before, page.said()]).toEqual([0, [words('Max ms')]]);
    expect(page.c.traces()).toEqual([ROW]);
  });

  it('holds the background refresh without a word', async () => {
    const page = await boot();
    open.at(-1)!.next({ kind: 'end', end: { complete: true, reason: 'exhausted' } });
    open.at(-1)!.complete();
    const refresh = async () => { page.c.nextBgPollAt = 0; page.c.nextBgListAt = 0; page.c.poll(); await page.settle(); };

    const before = asked.length;
    await page.min.type('5e');
    await refresh();
    expect([asked.length - before, page.said(), page.red()]).toEqual([0, [], []]);

    await page.min.type('5');
    await refresh();
    expect([asked.length - before, asked.at(-1)!.minDurationMs]).toEqual([1, 5]);
  });

  it('goes with Clear, text and all', async () => {
    const page = await boot();
    await page.min.type('5e');
    await page.click('Apply');
    const before = asked.length;
    await page.click('Clear');
    expect([page.min.text(), page.said(), page.red(), asked.length - before]).toEqual(['', [], [], 1]);
  });

  // The bar stands over every tab, and a list that is not on screen is not loaded: no search
  // follows Clear there to take the words away.
  it('goes with Clear over the Service Graph too', async () => {
    const page = await boot();
    page.c.setMainTab('graph');
    await page.min.type('5e');
    await page.click('Apply');
    expect(page.said()).toEqual([words('Min ms')]);
    const before = asked.length;
    await page.click('Clear');
    expect([page.min.text(), page.said(), page.red(), asked.length - before]).toEqual(['', [], [], 0]);
  });

  it('is the Filter mode\'s alone: in TraceQL mode nothing is said of it', async () => {
    const page = await boot();
    await page.min.type('5e');
    await page.click('Apply');
    await page.click('TraceQL');
    expect(page.said()).toEqual([]);
    await page.click('Filter');
    expect([page.said(), page.red()]).toEqual([[], []]);
  });

  it('keeps the phone\'s filter sheet open, and opens it for a search asked for outside it', async () => {
    const page = await boot();
    (page.el.querySelector('.phone-search') as any).getClientRects = () => [{}];
    const sheet = () => page.el.querySelector('.hdr-sheet')!.classList.contains('open');
    const bar = page.el.querySelector('.sheet-foot .sheet-apply') as HTMLButtonElement;

    page.c.openFilters();
    await page.min.type('5e');
    bar.click();
    await page.settle();
    expect(sheet()).toBe(true);
    await page.click('6h');
    expect(sheet()).toBe(true);

    page.c.closeFilters();
    page.el.querySelector('.phone-search input')!.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', bubbles: true }));
    await page.settle();
    expect([sheet(), page.said()]).toEqual([true, [words('Min ms')]]);

    await page.min.type('5');
    bar.click();
    await page.settle();
    expect(sheet()).toBe(false);
  });

  // Wider than a phone nothing shows that the sheet is open, and Escape would close it first.
  it('leaves the sheet closed wider than a phone', async () => {
    const page = await boot();
    (page.el.querySelector('.phone-search') as any).getClientRects = () => [];
    await page.min.type('5e');
    await page.min.enter();
    expect(page.c.filtersOpen()).toBe(false);
  });

  it('is named to the rule editor as a bound the rule leaves out', async () => {
    const page = await boot();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    page.c.filterService = 'checkout';
    await page.max.type('250ms');
    await page.click('Alert');
    expect(navigate.mock.calls.at(-1)![1]!.queryParams).toMatchObject({ q: '{ service = "checkout" }', dropped: 'max' });
  });
});
