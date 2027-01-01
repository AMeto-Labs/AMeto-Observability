import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Observable, Subscriber, of } from 'rxjs';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanQueryParams, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * THE FILTER BAR'S DURATION BOUNDS GO TO THE SERVER AS TYPED (D7).
 *
 * <p>The server used to drop a bound that was not a whole number above 0, and the page did not send
 * a 0 at all. Now the server applies 0 and a part of a millisecond exactly and refuses what it
 * cannot apply. The page lets its fields hold such bounds and sends them, and the server's refusal —
 * a minimum above the maximum among them — reaches the banner that already shows a refused query.</p>
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

describe('the Traces page\'s duration bounds', () => {
  let asked: (SpanQueryParams & { max?: number })[];
  let open: Subscriber<StreamFrame<TraceRowDto>>[];

  async function boot(url?: string) {
    asked = [];
    open  = [];
    const api: Partial<ApiService> = {
      streamTraceList: ((p: SpanQueryParams & { max?: number }) => {
        asked.push(p);
        return new Observable<StreamFrame<TraceRowDto>>(s => { open.push(s); });
      }) as any,
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
      getTrace:         () => NEVER as any,
      getTraceLogs:     () => NEVER as any,
      getServiceGraph:  () => NEVER as any,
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
    // The page reads its fields off the root route's address as it starts.
    if (url) await TestBed.inject(Router).navigateByUrl(url);
    const fixture = TestBed.createComponent(TracesComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  afterEach(() => TestBed.resetTestingModule());

  it('lets a field hold 0 and a part of a millisecond', async () => {
    const fixture = await boot();
    const fields = [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLInputElement>('input.dur-input')];
    expect(fields.map(f => [f.placeholder, f.min, f.step])).toEqual([['Min ms', '0', 'any'], ['Max ms', '0', 'any']]);
  });

  it('sends 0 and a part of a millisecond as they are typed', async () => {
    const fixture = await boot();
    const c = fixture.componentInstance as any;
    c.filterMinDurationMs = 0;
    c.filterMaxDurationMs = 0.5;
    c.applyFilters();
    expect(asked.at(-1)).toMatchObject({ minDurationMs: 0, maxDurationMs: 0.5 });
  });

  // Enter in the name's field has always run the search; in these two it did nothing, and nothing
  // said that the bound was not applied.
  it('runs the search on Enter in either field, with the bound just typed', async () => {
    for (const [placeholder, min, max] of [['Min ms', 250, undefined], ['Max ms', undefined, 250]] as const) {
      const fixture = await boot();
      const field = (fixture.nativeElement as HTMLElement).querySelector<HTMLInputElement>(`input[placeholder="${placeholder}"]`)!;
      const before = asked.length;
      field.value = '250';
      field.dispatchEvent(new Event('input', { bubbles: true }));
      field.dispatchEvent(new KeyboardEvent('keyup', { key: '0', bubbles: true }));
      expect({ placeholder, asked: asked.length - before }).toEqual({ placeholder, asked: 0 });

      field.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', bubbles: true }));
      expect({ placeholder, asked: asked.length - before }).toEqual({ placeholder, asked: 1 });
      const sent = asked.at(-1)!;
      expect({ placeholder, sent: [sent.minDurationMs, sent.maxDurationMs] }).toEqual({ placeholder, sent: [min, max] });
      TestBed.resetTestingModule();
    }
  });

  /**
   * A Min or Max ms off the page's address is the number it spells, or no bound. A blank one — `%20`,
   * and `+`, which an address reads as a space — used to read as 0, "at most 0 ms", and text as NaN,
   * which went to the server and back into the address.
   */
  it('reads a bound off its address as the number it spells, or none', async () => {
    for (const [raw, ms] of [['abc', null], ['%20', null], ['+', null], ['%2B', null], ['Infinity', null],
                             ['0', 0], ['0.5', 0.5], ['1e-7', 1e-7]] as const) {
      const fixture = await boot(`/?min=${raw}&max=${raw}`);
      const c = fixture.componentInstance as any;
      const sent = asked.at(-1);
      expect({ raw, fields: [c.filterMinDurationMs, c.filterMaxDurationMs], sent: [sent?.minDurationMs ?? null, sent?.maxDurationMs ?? null] })
        .toEqual({ raw, fields: [ms, ms], sent: [ms, ms] });
      TestBed.resetTestingModule();
    }
  });

  it('shows the server\'s refusal of a minimum above the maximum in the banner', async () => {
    const fixture = await boot();
    const c = fixture.componentInstance as any;
    c.filterMinDurationMs = 5;
    c.filterMaxDurationMs = 2;
    c.applyFilters();
    expect(asked.at(-1)).toMatchObject({ minDurationMs: 5, maxDurationMs: 2 });

    const refusal = 'No span lasts at least 5 ms and at most 2 ms: minDurationMs is above maxDurationMs';
    open.at(-1)!.error(new Error(refusal));
    fixture.detectChanges();
    await fixture.whenStable();
    const banner = (fixture.nativeElement as HTMLElement).querySelector('.tql-error');
    expect(banner?.textContent).toContain(refusal);
  });
});
