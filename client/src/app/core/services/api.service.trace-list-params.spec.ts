import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ApiService } from './api.service';

/**
 * A DURATION BOUND GOES TO THE SERVER WHENEVER IT IS SET, 0 INCLUDED (D7).
 *
 * <p>The trace list's query string dropped a bound that was falsy, so "at most 0 ms" was never
 * sent — harmless while the server dropped 0 as well, wrong once it applies it. Both roads, the
 * buffered list and its stream, build the string in one place; both are read here.</p>
 */
class FakeEventSource {
  static readonly opened: FakeEventSource[] = [];
  onmessage: ((e: unknown) => void) | null = null;
  onerror: (() => void) | null = null;
  constructor(readonly url: string) { FakeEventSource.opened.push(this); }
  addEventListener(): void { /* no frames here */ }
  close(): void { /* no-op */ }
}

describe('the trace list\'s duration bounds on the wire', () => {
  let http: HttpTestingController;
  let api: ApiService;
  const realEventSource = (globalThis as unknown as { EventSource?: unknown }).EventSource;

  beforeEach(() => {
    FakeEventSource.opened.length = 0;
    (globalThis as unknown as { EventSource: unknown }).EventSource = FakeEventSource;
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    api  = TestBed.inject(ApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    (globalThis as unknown as { EventSource: unknown }).EventSource = realEventSource;
  });

  /** The bounds a URL carries, by name. */
  function bounds(url: string): Record<string, string | null> {
    const q = new URLSearchParams(url.slice(url.indexOf('?') + 1));
    return { minDurationMs: q.get('minDurationMs'), maxDurationMs: q.get('maxDurationMs') };
  }

  it('sends 0 and a part of a millisecond on the buffered list', () => {
    api.searchTraces({ minDurationMs: 0, maxDurationMs: 0.5 }).subscribe();
    const req = http.expectOne(r => r.url.startsWith('/api/traces?'));
    expect(bounds(req.request.url)).toEqual({ minDurationMs: '0', maxDurationMs: '0.5' });

    api.searchTraces({ minDurationMs: 250 }).subscribe();
    expect(bounds(http.expectOne(r => r.url.startsWith('/api/traces?')).request.url))
      .toEqual({ minDurationMs: '250', maxDurationMs: null });
  });

  it('sends them on the stream, and leaves out a bound that is not set', () => {
    api.streamTraceList({ minDurationMs: 0, maxDurationMs: 0 }).subscribe();
    http.expectOne('/api/auth/sse-ticket').flush({ ticket: 'tk' });
    expect(bounds(FakeEventSource.opened.at(-1)!.url)).toEqual({ minDurationMs: '0', maxDurationMs: '0' });

    api.streamTraceList({ service: 'api' }).subscribe();
    http.expectOne('/api/auth/sse-ticket').flush({ ticket: 'tk' });
    expect(bounds(FakeEventSource.opened.at(-1)!.url)).toEqual({ minDurationMs: null, maxDurationMs: null });
  });
});
