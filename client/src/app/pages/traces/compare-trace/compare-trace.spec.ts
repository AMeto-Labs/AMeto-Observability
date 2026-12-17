import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { CompareTraceComponent } from './compare-trace';
import { ApiService } from '../../../core/services/api.service';
import { SpanDto } from '../../../core/models/span.model';

const MS = 1_000_000;

function span(id: string, parentSpanId: string, lastedMs: number): SpanDto {
  return {
    traceId: 't', spanId: id, parentSpanId, name: 'op ' + id, serviceName: 'api', kind: 'Internal', status: 'Unset',
    httpStatusCode: null, startTimeUnixNano: 1_700_000_000_000_000_000, durationNanos: lastedMs * MS, attributes: {},
  };
}
/** A trace by its root's duration; its child starts first in the answer. */
const whole = (ms: number, none = '') => [span('child', 'root', 7), span('root', none, ms)];
/** A trace whose root was not received: its first span lasted 300 ms. */
const CUT = [span('x', 'f0f0f0f0f0f0f0f0', 300), span('y', 'x', 12)];

/**
 * THE TOTALS ARE THE ROOTS' (#210). For a trace that came without its root the total was its first
 * span's, whichever that was, and the Δ was taken from it. Neither is known.
 */
describe('the Compare tab\'s totals', () => {
  async function totals(traceA: SpanDto[], traceB: SpanDto[]) {
    TestBed.configureTestingModule({
      imports: [CompareTraceComponent],
      providers: [
        { provide: ApiService, useValue: { compareTraces: () => of({ traceA, traceB }) } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      ],
    });
    const fixture = TestBed.createComponent(CompareTraceComponent);
    const c = fixture.componentInstance;
    c.traceAInput = 'a';
    c.traceBInput = 'b';
    c.compare();
    fixture.detectChanges();
    await fixture.whenStable();
    const items = [...(fixture.nativeElement as HTMLElement).querySelectorAll('.cmp-sum-item')].slice(0, 3);
    TestBed.resetTestingModule();
    return items.map(i => {
      const val = i.querySelector('.cmp-sum-val')!;
      const cls = ['none', 'faster', 'slower'].filter(k => val.classList.contains(k)).join(' ');
      return [val.textContent!.trim(), cls, i.querySelector('.cmp-sum-why')?.textContent?.trim() ?? ''];
    });
  }
  const UNKNOWN = ['—', 'none', 'no root span'], NO_DIFF = ['—', 'none', ''];

  it('are the two roots\' durations and the difference between them', async () => {
    expect(await totals(whole(184), whole(412))).toEqual([['184.00ms', '', ''], ['412.00ms', '', ''], ['+228.00ms', 'slower', '']]);
    expect(await totals(whole(412, '0000000000000000'), whole(184)))
      .toEqual([['412.00ms', '', ''], ['184.00ms', '', ''], ['−228.00ms', 'faster', '']]);
  });

  it('are not known of a trace that came without its root, nor is the difference', async () => {
    expect(await totals(whole(184), CUT)).toEqual([['184.00ms', '', ''], UNKNOWN, NO_DIFF]);
    expect(await totals(CUT, whole(184))).toEqual([UNKNOWN, ['184.00ms', '', ''], NO_DIFF]);
    expect(await totals(CUT, CUT)).toEqual([UNKNOWN, UNKNOWN, NO_DIFF]);
  });

  it('are 0 of a root that lasted nothing', async () => {
    expect(await totals(whole(0), whole(0))).toEqual([['0ns', '', ''], ['0ns', '', ''], ['±0', '', '']]);
    expect(await totals(whole(0), whole(5))).toEqual([['0ns', '', ''], ['5.00ms', '', ''], ['+5.00ms', 'slower', '']]);
  });
});
