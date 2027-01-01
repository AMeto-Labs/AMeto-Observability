import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { describe, it, expect, afterEach } from 'vitest';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * A ROW FITS A NARROW LIST. Beside an open trace the badge was cut off and a scroll bar stood under
 * the rows. The year is dropped there and the span count moves down to the services: by the styles
 * (traces.scss, the narrow list), which jsdom does not lay out. This holds the row they work on.
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;
// No layout, no height: the virtualizer would render no row (as in the sibling specs).
Object.defineProperty(HTMLElement.prototype, 'offsetHeight', {
  configurable: true,
  get(this: HTMLElement) { return this.classList.contains('trace-rows') ? 600 : 62; },
});

describe('a row of the trace list', () => {
  async function boot(spanCount: number) {
    const at = new Date(2026, 11, 17, 11, 5, 6, 172).getTime();
    const row: TraceRowDto = {
      traceId: 't', spanId: 'a', name: 'GET /orders', serviceName: 'api', services: ['api', 'orders'], status: 'Ok', httpMethod: 'GET',
      httpPath: '/orders', httpStatusCode: 200, startTimeUnixNano: at * 1_000_000, durationNanos: 5_000_000, spanCount, hasRoot: true,
    };
    const api: Partial<ApiService> = {
      streamTraceList:  () => of({ kind: 'row', row } as StreamFrame<TraceRowDto>, { kind: 'end', end: { complete: true } } as StreamFrame<TraceRowDto>),
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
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
    const el = (fixture.nativeElement as HTMLElement).querySelector('.trace-row')!;
    const texts = (selector: string) => [...el.querySelectorAll(selector)].map(e => e.textContent!.trim());
    return { texts, hint: el.querySelector<HTMLElement>('.trace-ts')!.title };
  }

  afterEach(() => TestBed.resetTestingModule());

  it('has the whole date, its year apart, and the whole of it in the hint', async () => {
    const { texts, hint } = await boot(3);
    expect([texts('.trace-ts'), texts('.ts-year'), hint]).toEqual([['17/12/2026 11:05:06.172'], ['/2026'], '17/12/2026 11:05:06.172']);
  });

  it('has the span count on its first line and, for a narrow list, after the services; none for one span', async () => {
    const many = await boot(3);
    expect([many.texts('.trace-ts-line .span-count'), many.texts('.trace-svc-chips > *')]).toEqual([['3 spans'], ['api', 'orders', '3 spans']]);
    TestBed.resetTestingModule();
    expect((await boot(1)).texts('.span-count')).toEqual([]);
  });
});
