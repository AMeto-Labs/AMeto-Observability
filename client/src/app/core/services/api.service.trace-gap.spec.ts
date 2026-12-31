import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ApiService } from './api.service';
import { ComparedTraces, TraceRead } from '../models/span.model';

/** WHAT THE SERVER SAYS A TRACE LACKS IS IN A HEADER, beside a body that looks whole. */
describe('the header of a trace that was not read whole', () => {
  let http: HttpTestingController;
  let api: ApiService;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
    api  = TestBed.inject(ApiService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  const headers = (said: string | null): Record<string, string> => said === null ? {} : { 'X-Ameto-Trace-Incomplete': said };

  it('is the open trace\'s gap', () => {
    const spans = [{ spanId: 'a' }] as any[];
    for (const [said, gap] of [[null, null], ['retry', 'retry'], ['unreadable', 'unreadable'], ['other', null]] as const) {
      let read: TraceRead | null = null;
      api.getTrace('t/1').subscribe(r => read = r);
      http.expectOne('/api/traces/t%2F1').flush(spans, { headers: headers(said) });
      expect({ said, read }).toEqual({ said, read: { spans, gap } });
    }
  });

  it('is its flame graph\'s own', () => {
    for (const [said, gap] of [[null, null], ['retry', 'retry']] as const) {
      let read: unknown = null;
      api.getFlamegraph('t/1').subscribe(r => read = r);
      http.expectOne('/api/traces/t%2F1/flamegraph').flush({ spanId: 'a' }, { headers: headers(said) });
      expect({ said, read }).toEqual({ said, read: { root: { spanId: 'a' }, gap } });
    }
  });

  it('names either of two compared traces, or both', () => {
    const body = { traceA: [{ spanId: 'a' }], traceB: [] } as any;
    for (const [said, gapA, gapB] of [
      [null, null, null], ['a=retry', 'retry', null], ['b=unreadable', null, 'unreadable'], ['a=unreadable, b=retry', 'unreadable', 'retry'],
    ] as const) {
      let read: ComparedTraces | null = null;
      api.compareTraces('1', '2').subscribe(r => read = r);
      http.expectOne('/api/traces/compare?a=1&b=2').flush(body, { headers: headers(said) });
      expect({ said, read }).toEqual({ said, read: { ...body, gapA, gapB } });
    }
  });
});
