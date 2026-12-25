import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { Observable, Subject, of, throwError } from 'rxjs';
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

const ID = '0af7651916cd43dd8448eb211c80319c', GONE = 'fffffffffffffffffffffffffffffff1';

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
    c.traceAInput = ID;
    c.traceBInput = GONE;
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
  const UNKNOWN = ['—', 'none', 'no root span'], NOTHING = ['—', 'none', 'no spans found'], NO_DIFF = ['—', 'none', ''];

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

  it('are not known of a trace that has no spans: it was 0ns, and faster by all of the other', async () => {
    expect(await totals(whole(184), [])).toEqual([['184.00ms', '', ''], NOTHING, NO_DIFF]);
    expect(await totals([], whole(184))).toEqual([NOTHING, ['184.00ms', '', ''], NO_DIFF]);
    expect(await totals(CUT, [])).toEqual([UNKNOWN, NOTHING, NO_DIFF]);
  });

  it('are 0 of a root that lasted nothing', async () => {
    expect(await totals(whole(0), whole(0))).toEqual([['0ns', '', ''], ['0ns', '', ''], ['±0', '', '']]);
    expect(await totals(whole(0), whole(5))).toEqual([['0ns', '', ''], ['5.00ms', '', ''], ['+5.00ms', 'slower', '']]);
  });
});

/** THE TAB SAYS WHAT IT DID WITH THE TWO IDS. It asked the server about text that is no ID and showed the
 *  request that failed, and after an answer with no spans it still invited the user to enter the IDs. */
describe('the Compare tab over what it was given', () => {
  const INVITED = 'Enter two trace IDs above and click Compare';
  const refused = (which: string) => `Trace ${which} is not a trace ID: it takes 32 characters, 0-9 and a-f`;

  function boot(answer: (a: string, b: string) => Observable<{ traceA: SpanDto[]; traceB: SpanDto[] }>) {
    const asked: [string, string][] = [];
    TestBed.configureTestingModule({
      imports: [CompareTraceComponent],
      providers: [
        { provide: ApiService, useValue: { compareTraces: (a: string, b: string) => { asked.push([a, b]); return answer(a, b); } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const fixture = TestBed.createComponent(CompareTraceComponent);
    const root = fixture.nativeElement as HTMLElement;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    const inputs = () => [...root.querySelectorAll<HTMLInputElement>('.cmp-id-input')];
    const type = async (at: 0 | 1, text: string) => {
      const i = inputs()[at];
      i.value = text;
      i.dispatchEvent(new Event('input', { bubbles: true }));
      await settle();
    };
    return {
      asked, settle, type,
      compare: async (a: string, b: string) => { await settle(); await type(0, a); await type(1, b); root.querySelector<HTMLElement>('.cmp-btn')!.click(); await settle(); },
      /** The words each field is described by, for a screen reader. */
      told: () => inputs().map(i => { const by = i.getAttribute('aria-describedby'); return by && root.querySelector('#' + by)!.textContent!.trim(); }),
      says: () => ({
        errors: [...root.querySelectorAll('.cmp-error[role=alert]')].map(e => e.textContent!.trim()),
        red: inputs().map(i => [i.classList.contains('bad'), i.getAttribute('aria-invalid')]),
        body: root.querySelector('.cmp-empty')?.textContent?.trim() ?? null,
        spans: [...root.querySelectorAll('.cmp-sum-val')].slice(3).map(v => v.textContent!.trim()),
      }),
    };
  }
  const CALM = [[false, null], [false, null]], RED = [true, 'true'];
  afterEach(() => TestBed.resetTestingModule());

  it('says that neither trace has spans', async () => {
    const t = boot(() => of({ traceA: [], traceB: [] }));
    await t.settle();
    expect(t.says()).toEqual({ errors: [], red: CALM, body: INVITED, spans: [] });
    await t.compare(ID, GONE);
    expect(t.says()).toEqual({ errors: [], red: CALM, body: 'No spans found for either trace', spans: [] });
    await t.compare(ID, 'zz');   // and takes it back when it has asked nothing
    expect(t.says().body).toBe(INVITED);
  });

  it('does not ask about text that is no trace ID, and says which field holds it', async () => {
    const t = boot(() => of({ traceA: whole(5), traceB: whole(6) }));
    for (const [a, b, bad] of [[ID, 'zz', ['B']], ['zz', ID, ['A']], [ID.slice(1), ID + '0', ['A', 'B']], [ID, 'g' + ID.slice(1), ['B']]] as const) {
      await t.compare(a, b);
      expect({ a, b, ...t.says() }).toEqual({ a, b, errors: bad.map(refused), red: [0, 1].map(i => bad.includes('AB'[i] as never) ? RED : [false, null]), body: INVITED, spans: [] });
      expect({ a, b, told: t.told() }).toEqual({ a, b, told: ['A', 'B'].map(w => bad.includes(w as never) ? refused(w) : null) });
    }
    expect(t.asked).toEqual([]);
  });

  it('takes an ID in capitals and with spaces around it, as the server and the field do', async () => {
    const t = boot(() => of({ traceA: whole(5), traceB: whole(6) }));
    await t.compare(` ${ID.toUpperCase()} `, GONE);
    expect(t.asked).toEqual([[ID.toUpperCase(), GONE]]);
    expect(t.says()).toEqual({ errors: [], red: CALM, body: null, spans: ['2', '2'] });
  });

  it('takes the word back when the field is typed in, and only of that field', async () => {
    const t = boot(() => of({ traceA: whole(5), traceB: whole(6) }));
    await t.compare('zz', 'yy');
    await t.type(1, ID);
    expect(t.says()).toEqual({ errors: [refused('A')], red: [RED, [false, null]], body: INVITED, spans: [] });
  });

  it('leaves no comparison of other traces under a refused ID, not even one still on its way', async () => {
    const answers: Subject<{ traceA: SpanDto[]; traceB: SpanDto[] }>[] = [];
    const t = boot(() => { answers.push(new Subject()); return answers.at(-1)!; });
    await t.compare(ID, GONE);
    expect(t.says().body).toBe('Loading…');
    await t.compare(ID, 'zz');
    answers[0].next({ traceA: whole(5), traceB: whole(6) });
    await t.settle();
    expect(t.says()).toEqual({ errors: [refused('B')], red: [[false, null], RED], body: INVITED, spans: [] });
  });

  it('still says that a comparison failed, and does not call it an answer', async () => {
    const t = boot(() => throwError(() => ({ message: 'store is shutting down' })));
    await t.compare(ID, GONE);
    expect(t.says()).toEqual({ errors: ['store is shutting down'], red: CALM, body: INVITED, spans: [] });
  });
});

/** A TRACE THAT WAS NOT READ WHOLE says so under its total, and its count is the least; one that was not found then
 *  may be in what was not read. */
describe('the Compare tab over a trace that was not read whole', () => {
  type Gap = 'retry' | 'unreadable' | null;
  async function summary(traceA: SpanDto[], gapA: Gap, traceB: SpanDto[], gapB: Gap) {
    TestBed.configureTestingModule({
      imports: [CompareTraceComponent],
      providers: [
        { provide: ApiService, useValue: { compareTraces: () => of({ traceA, traceB, gapA, gapB }) } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
      ],
    });
    const fixture = TestBed.createComponent(CompareTraceComponent);
    const c = fixture.componentInstance;
    c.traceAInput = ID;
    c.traceBInput = GONE;
    c.compare();
    fixture.detectChanges();
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const said = [...root.querySelectorAll('.cmp-sum-item')].map(i => {
      const val = i.querySelector('.cmp-sum-val')!, why = i.querySelector('.cmp-sum-why');
      return val.textContent!.trim() + (val.classList.contains('none') ? ' (none)' : '')
        + (why ? `: ${why.classList.contains('gap') ? '! ' : ''}${why.textContent!.trim()}` : '');
    });
    const more = { table: !!root.querySelector('.cmp-table-wrap'), body: root.querySelector('.cmp-empty')?.textContent?.trim() ?? null };
    TestBed.resetTestingModule();
    return { said, ...more };
  }
  const TABLE = { table: true, body: null }, NO_TABLE = { table: false, body: null };

  it('has the least count of spans, and the totals and the difference it has', async () => {
    expect(await summary(whole(412), 'retry', whole(184), null))
      .toEqual({ said: ['412.00ms: ! spans may be missing', '184.00ms', '−228.00ms', '≥ 2', '2'], ...TABLE });
    expect(await summary(whole(412), null, whole(184), 'unreadable'))
      .toEqual({ said: ['412.00ms', '184.00ms: ! spans may be missing', '−228.00ms', '2', '≥ 2'], ...TABLE });
  });

  it('says that spans may be missing when the root is not among them', async () => {
    expect(await summary(CUT, 'retry', CUT, null))
      .toEqual({ said: ['— (none): ! spans may be missing', '— (none): no root span', '— (none)', '≥ 2', '2'], ...TABLE });
  });

  it('is not one with no spans when none of it was found', async () => {
    expect(await summary(whole(412), null, [], 'unreadable'))
      .toEqual({ said: ['412.00ms', '— (none): ! not found, not all read', '— (none)', '2', '— (none)'], ...TABLE });
    expect(await summary([], 'retry', whole(412), null))
      .toEqual({ said: ['— (none): ! not found, not all read', '412.00ms', '— (none)', '— (none)', '2'], ...TABLE });
  });

  it('is told from the other when neither was found', async () => {
    expect(await summary([], 'retry', [], null))
      .toEqual({ said: ['— (none): ! not found, not all read', '— (none): no spans found', '— (none)', '— (none)', '0'], ...NO_TABLE });
    expect(await summary([], null, [], 'unreadable'))
      .toEqual({ said: ['— (none): no spans found', '— (none): ! not found, not all read', '— (none)', '0', '— (none)'], ...NO_TABLE });
    expect(await summary([], null, [], null)).toEqual({ said: [], table: false, body: 'No spans found for either trace' });
  });

  it('is forgotten by the next comparison', async () => {
    const cut = { traceA: [], traceB: [], gapA: 'retry', gapB: 'retry' };
    const answers = [cut, { traceA: whole(412), traceB: whole(184), gapA: null, gapB: null }, cut];
    TestBed.configureTestingModule({
      imports: [CompareTraceComponent],
      providers: [
        { provide: ApiService, useValue: { compareTraces: () => of(answers.shift()) } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    const c = TestBed.createComponent(CompareTraceComponent).componentInstance;
    c.traceAInput = ID;
    c.traceBInput = GONE;
    c.compare();
    expect([c.gapA(), c.gapB()]).toEqual(['retry', 'retry']);
    c.compare();
    expect([c.gapA(), c.gapB(), c.spansA().length]).toEqual([null, null, 2]);
    c.compare();
    expect([c.gapA(), c.gapB()]).toEqual(['retry', 'retry']);
    c.traceBInput = 'zz';   // asked nothing
    c.compare();
    expect([c.gapA(), c.gapB()]).toEqual([null, null]);
    TestBed.resetTestingModule();
  });
});
