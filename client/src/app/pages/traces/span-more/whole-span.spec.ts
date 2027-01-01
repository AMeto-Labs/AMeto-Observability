import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { SpanDto, SpanMoreDto } from '../../../core/models/span.model';
import { WholeSpanStore } from './whole-span';

const span = (spanId: string, more: Partial<SpanDto> = {}): SpanDto => ({
  traceId: 't/1', spanId, parentSpanId: '', name: 'op', serviceName: 'gateway', kind: 'Internal', status: 'Error',
  httpStatusCode: null, startTimeUnixNano: 1, durationNanos: 1, attributes: {}, ...more,
});
const urlOf = (spanId: string) => `/api/traces/t%2F1/spans/${spanId}/events`;
const ALL: SpanMoreDto = {
  statusMessage: 'no', events: [], links: [], droppedEvents: 0, droppedLinks: 0, leftOutEvents: 0, leftOutLinks: 0,
};

/** THE OPEN SPAN IS READ WHOLE: once, and only when its trace has not brought all of it. */
describe('the open span, whole', () => {
  let http: HttpTestingController;
  let store: WholeSpanStore;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [WholeSpanStore, provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
    store = TestBed.inject(WholeSpanStore);
    http  = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  it('is read when it has or had events or links, or a status text that goes on', () => {
    for (const [id, more] of [['e', { eventCount: 1 }], ['l', { linkCount: 1 }], ['s', { statusMessage: 'It took too lo…' }], ['e0', { eventCount: 0 }], ['l0', { linkCount: 0 }]] as const) {
      store.open(span(id, more));
      expect({ id, of: store.of(span(id)) }).toEqual({ id, of: 'reading' });
      http.expectOne(urlOf(id)).flush(ALL);
      expect({ id, of: store.of(span(id)) }).toEqual({ id, of: ALL });
    }
  });

  it('is not when its trace has brought all there is', () => {
    store.open(span('a'));
    store.open(span('b', { statusMessage: 'It took too long' }));
    http.expectNone(() => true);
    expect([store.of(span('a')), store.of(span('b'))]).toEqual([null, null]);
  });

  it('is read once', () => {
    const a = span('a', { eventCount: 1 });
    store.open(a);
    store.open({ ...a });   // its trace was read again meanwhile
    http.expectOne(urlOf('a')).flush(ALL);
    store.open({ ...a });
    http.expectNone(() => true);
  });

  it('is the last one opened: the read for the one before it stops, and its answer is of no other', () => {
    const a = span('a', { eventCount: 1 }), b = span('b', { eventCount: 1 });
    store.open(a);
    const first = http.expectOne(urlOf('a'));
    store.open(b);
    expect(first.cancelled).toBe(true);
    http.expectOne(urlOf('b')).flush(ALL);
    expect([store.of(a), store.of(b), store.of({ ...b, traceId: 'other' })]).toEqual([null, ALL, null]);
  });

  it('that could not be read is read again when asked, and when it is opened again', () => {
    const a = span('a', { eventCount: 1 });
    const fail = () => http.expectOne(urlOf('a')).flush(null, { status: 503, statusText: 'closed' });
    store.open(a);
    fail();
    expect(store.of(a)).toBe('unread');
    store.read(a);
    expect(store.of(a)).toBe('reading');
    fail();
    store.open(a);
    http.expectOne(urlOf('a')).flush(ALL);
    expect(store.of(a)).toEqual(ALL);
  });

  it('is not waited for when the page is left', () => {
    store.open(span('a', { eventCount: 1 }));
    const read = http.expectOne(urlOf('a'));
    TestBed.resetTestingModule();
    expect(read.cancelled).toBe(true);
  });
});
