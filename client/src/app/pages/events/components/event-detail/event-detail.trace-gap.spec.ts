import { ComponentFixture, TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { Subject, of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { EventDto } from '../../../../core/models/event.model';
import { SpanDto, TraceGap, TraceRead } from '../../../../core/models/span.model';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { EventDetailComponent } from './event-detail';

const RETRY = 'Some spans may be missing: a storage file did not open this time';
const DEAD  = 'Some spans may be missing: a storage file could not be read. The server log names it';
const NONE_RETRY = 'No spans found, but a storage file did not open: the trace may be in it';
const NONE_DEAD  = 'No spans found, but a storage file could not be read: the trace may be in it';
const NONE  = 'No spans found for this trace.';

/** The Trace tab of a log says that its trace was not read whole, in the words of the Traces page's card. */
describe('Event detail — a trace that was not read whole', () => {
  let fixture: ComponentFixture<EventDetailComponent>;
  let reads: [string, Subject<TraceRead>][];

  const span = (spanId: string, atMs: number): SpanDto => ({
    traceId: 't', spanId, parentSpanId: '', name: 'op ' + spanId, serviceName: 'gateway', kind: 'Internal',
    status: 'Ok', httpStatusCode: null, startTimeUnixNano: 1e18 + atMs * 1e6, durationNanos: 1e6, attributes: {},
  });
  const A = span('a', 1), B = span('b', 2), C = span('c', 3);

  const el     = () => fixture.nativeElement as HTMLElement;
  const text   = (e: Element | null | undefined) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const button = () => el().querySelector<HTMLButtonElement>('.read-again');
  const log = async (id: string, tr: string) => {
    fixture.componentRef.setInput('event',
      { '@t': '2026-10-01T09:00:00.0000000Z', '@mt': 'x', '@l': 'Information', '@tr': tr, id, props: {} } as EventDto);
    await fixture.whenStable();
    fixture.componentInstance.detailTab.set('trace');
    await fixture.whenStable();
  };
  const answer = async (spans: SpanDto[], gap: TraceGap | null) => {
    reads.at(-1)![1].next({ spans, gap });
    await fixture.whenStable();
  };
  const again = async () => { button()!.click(); await fixture.whenStable(); };
  /** The words, whether they warn over spans or stand in their place, the button, and what is drawn of the trace. */
  const shown = () => {
    const gap = el().querySelector('.tr-gap');
    return {
      says:   [...el().querySelectorAll('.tr-gap [role=status], .tr-empty')].map(text).join(' | ') || null,
      over:   !!gap?.querySelector(':scope > lucide-icon'),
      button: button() ? (button()!.getAttribute('aria-busy') ?? 'ready') : null,
      waits:  !!el().querySelector('.tr-wf-skeletons'),
      spans:  [...el().querySelectorAll('.ev-wf-row .ev-wf-op')].map(text),
    };
  };
  const quiet = { says: null, over: false, button: null, waits: false, spans: [] as (string | null)[] };

  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    reads = [];
    const getTrace = (id: string) => { const s = new Subject<TraceRead>(); reads.push([id, s]); return s; };
    TestBed.configureTestingModule({
      providers: [
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
        { provide: AuthService, useValue: { can: () => true } },
        { provide: ApiService, useValue: new Proxy({}, { get: (_, name) => name === 'getTrace' ? getTrace : () => of([]) }) },
      ],
    });
    fixture = TestBed.createComponent(EventDetailComponent);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  });

  it('says so over its spans, and reads it again in place', async () => {
    await log('1', 't1');
    expect(shown()).toEqual({ ...quiet, waits: true });
    await answer([B, A], 'retry');
    expect(shown()).toEqual({ ...quiet, says: RETRY, over: true, button: 'ready', spans: ['op a', 'op b'] });

    el().querySelectorAll<HTMLElement>('.ev-wf-row')[1].click();
    await again();
    expect(shown()).toEqual({ ...quiet, says: RETRY, over: true, button: 'true', spans: ['op a', 'op b'] });
    expect(el().querySelector('.tr-wf-loading')).toBeNull();
    await again();   // one read at a time
    expect(reads.map(r => r[0])).toEqual(['t1', 't1']);

    await answer([C], 'retry');   // of another file: the first two are not gone
    expect(shown().spans).toEqual(['op a', 'op b', 'op c']);
    await again();
    await answer([A, B, C], null);
    expect(shown()).toEqual({ ...quiet, spans: ['op a', 'op b', 'op c'] });
    expect(text(el().querySelector('.ev-wf-row--selected .ev-wf-op'))).toBe('op b');
  });

  it('says what may be the reason that none was found, and finds them when read again', async () => {
    await log('1', 't1');
    await answer([], 'retry');
    expect(shown()).toEqual({ ...quiet, says: NONE_RETRY, button: 'ready' });
    await again();
    expect(shown()).toEqual({ ...quiet, says: NONE_RETRY, button: 'true' });
    reads.at(-1)![1].error(new Error('no'));
    await fixture.whenStable();
    expect(shown()).toEqual({ ...quiet, says: NONE_RETRY, button: 'ready' });
    await again();
    await answer([A], null);
    expect(shown()).toEqual({ ...quiet, spans: ['op a'] });
  });

  it('keeps what it shows when the second read finds none or fails', async () => {
    await log('1', 't1');
    await answer([A, B], 'retry');
    const kept = { ...quiet, says: RETRY, over: true, button: 'ready', spans: ['op a', 'op b'] };
    await again();
    reads.at(-1)![1].error(new Error('no'));
    await fixture.whenStable();
    expect(shown()).toEqual(kept);
    await again();
    await answer([], 'retry');
    expect(shown()).toEqual(kept);
    await again();
    await answer([], null);   // read whole, and gone from the store since
    expect(shown()).toEqual({ ...quiet, spans: ['op a', 'op b'] });
  });

  it('does not take the answer to a log that was left', async () => {
    await log('1', 't1');
    await answer([A], 'retry');
    await again();
    const late = reads.at(-1)![1];
    await log('2', 't2');
    late.next({ spans: [A, B], gap: 'unreadable' });
    await fixture.whenStable();
    expect(shown()).toEqual({ ...quiet, waits: true });
    await answer([C], null);
    late.next({ spans: [A, B], gap: 'unreadable' });
    await fixture.whenStable();
    expect(shown()).toEqual({ ...quiet, spans: ['op c'] });
  });

  it('offers no other read when a file cannot be read', async () => {
    await log('1', 't1');
    await answer([A], 'unreadable');
    expect(shown()).toEqual({ ...quiet, says: DEAD, over: true, spans: ['op a'] });
    await log('2', 't2');
    await answer([], 'unreadable');
    expect(shown()).toEqual({ ...quiet, says: NONE_DEAD });
  });

  it('says that it could not be read, which is not that it has no spans', async () => {
    await log('1', 't1');
    reads.at(-1)![1].error(new Error('no'));
    await fixture.whenStable();
    expect(shown()).toEqual({ ...quiet, says: 'The trace could not be read.' });
    await log('2', 't2');
    expect(shown()).toEqual({ ...quiet, waits: true });
    await answer([], 'retry');
    await again();
    reads.at(-1)![1].error(new Error('no'));     // not found for that file still, and may be read again
    await fixture.whenStable();
    expect(shown()).toEqual({ ...quiet, says: NONE_RETRY, button: 'ready' });
  });

  it('says none of it of a trace that was, whatever log was open before', async () => {
    await log('1', 't1');
    await answer([A], 'retry');
    await log('2', 't2');
    expect(shown()).toEqual({ ...quiet, waits: true });
    await answer([], null);
    expect(shown()).toEqual({ ...quiet, says: NONE });
  });
});
