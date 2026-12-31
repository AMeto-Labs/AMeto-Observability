import { TestBed } from '@angular/core/testing';
import { HttpEventType, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, TestRequest } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from './api.service';
import { AuthService } from './auth.service';
import { authInterceptor } from '../interceptors/auth.interceptor';
import { EventQueryParams } from '../models/event.model';

/** The list of events is one request: no ticket before it, and no second question after a refusal. */
describe('the list of events in one request', () => {
  let http: HttpTestingController;
  let api: ApiService;
  let session = true;
  let token = 'jwt';
  let checks = 0;

  beforeEach(() => {
    session = true; token = 'jwt'; checks = 0;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]), provideHttpClient(withInterceptors([authInterceptor])), provideHttpClientTesting(),
        { provide: AuthService, useValue: {
          get token() { return token; }, hasSession: () => session, logout: () => { session = false; },
          refresh: () => { token = 'jwt-2'; return of({}); }, verifySession: () => { checks++; },
        } },
      ],
    });
    api  = TestBed.inject(ApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function ask(params: EventQueryParams = {}): { log: unknown[]; request: TestRequest; stop: () => void } {
    const log: unknown[] = [];
    const sub = api.streamEvents(params).subscribe({
      next: e => log.push(e.id), complete: () => log.push('COMPLETE'), error: (e: Error) => log.push('ERROR: ' + e.message),
    });
    return { log, request: http.expectOne(r => r.url.startsWith('/api/events?')), stop: () => sub.unsubscribe() };
  }

  const arrives = (request: TestRequest, partialText: string): void =>
    request.event({ type: HttpEventType.DownloadProgress, loaded: partialText.length, partialText } as never);

  it('carries the token itself and names the stream it wants', () => {
    const { request } = ask({ filter: "@l = 'Error'", count: 50 });
    expect(request.request.headers.get('Authorization')).toBe('Bearer jwt');
    // The server ends the streams of a revoked session, and knows a stream by this.
    expect(request.request.headers.get('Accept')).toBe('text/event-stream');
    expect(new URLSearchParams(request.request.url.split('?')[1]).get('count')).toBe('50');
  });

  it('gives each row as it arrives, once, and completes at done', () => {
    const { log, request } = ask();
    const text = 'data: {"id":"1"}\n\ndata: {"id":"2"}\n\nevent: done\ndata: {}\n\n';
    arrives(request, text.slice(0, 24));
    expect(log).toEqual(['1']);
    arrives(request, text.slice(0, 40));
    expect(log).toEqual(['1', '2']);
    request.flush(text);
    expect(log).toEqual(['1', '2', 'COMPLETE']);
  });

  it('lets the request end by itself after done, so that its connection serves the next one', () => {
    const { log, request } = ask();
    const text = 'data: {"id":"1"}\n\nevent: done\ndata: {}\n\n';
    arrives(request, text);
    expect(request.cancelled).toBe(false);
    request.flush(text);
    expect(log).toEqual(['1', 'COMPLETE']);
  });

  it('a connection lost after done lost nothing', () => {
    const { log, request } = ask();
    arrives(request, 'data: {"id":"1"}\n\nevent: done\ndata: {}\n\n');
    request.error(new ProgressEvent('error'));
    expect(log).toEqual(['1', 'COMPLETE']);
  });

  it("keeps the rows of a search that was stopped, and says the server's reason", () => {
    const { log, request } = ask();
    request.flush('data: {"id":"1"}\n\nevent: query-error\ndata: {"error":"Results shown are partial."}\n\n');
    expect(log).toEqual(['1', 'ERROR: Results shown are partial.']);
  });

  it('a stream that ends without an ending was cut', () => {
    const { log, request } = ask();
    request.flush('data: {"id":"1"}\n\ndata: {"id":');
    expect(log).toEqual(['1', 'ERROR: Failed to load events']);
  });

  it('a row that cannot be read does not stop the others', () => {
    const { log, request } = ask();
    request.flush('data: {oops\n\ndata: {"id":"2"}\n\nevent: done\ndata: {}\n\n');
    expect(log).toEqual(['2', 'COMPLETE']);
  });

  const busy = 'ERROR: The server is busy or unreachable. Try again in a moment.';
  for (const [status, body, said] of [
    [400, '{"error":"Unexpected token at 4"}', 'ERROR: Unexpected token at 4'],
    [400, 'no json', 'ERROR: Failed to load events'],
    [403, '{"error":"The traces are not yours to read."}', 'ERROR: The traces are not yours to read.'],
    [403, '', busy],
    [503, '{"error":"too many searches"}', busy],
  ] as const)
    it(`a refusal with ${status} ${body || 'and no words'}`, () => {
      const { log, request } = ask();
      request.flush(body, { status, statusText: 'x' });
      expect(log).toEqual([said]);
    });

  it('an expired token is renewed, and the list asked for again under the new one', () => {
    const { log, request } = ask();
    request.flush('', { status: 401, statusText: 'x' });
    const again = http.expectOne(r => r.url.startsWith('/api/events?'));
    expect(again.request.headers.get('Authorization')).toBe('Bearer jwt-2');
    again.flush('data: {"id":"1"}\n\nevent: done\ndata: {}\n\n');
    expect(log).toEqual(['1', 'COMPLETE']);
  });

  it('says nothing of a busy server to one who is signed out', () => {
    const { log, request } = ask();
    session = false;
    request.flush('', { status: 503, statusText: 'x' });
    expect(log).toEqual(['ERROR: Failed to load events']);
  });

  it('a connection that never was, and one lost after a row: the session is checked', () => {
    const never = ask();
    never.request.error(new ProgressEvent('error'));
    expect(never.log).toEqual(['ERROR: Failed to load events']);
    expect(checks).toBe(1);

    const lost = ask();
    arrives(lost.request, 'data: {"id":"1"}\n\n');
    lost.request.error(new ProgressEvent('error'));
    expect(lost.log).toEqual(['1', 'ERROR: Failed to load events']);
    expect(checks).toBe(2);
  });

  it('leaving the list ends the request', () => {
    const { request, stop } = ask();
    stop();
    expect(request.cancelled).toBe(true);
  });
});
