import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, Observable, of, throwError } from 'rxjs';
import { describe, it, expect, afterEach } from 'vitest';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanQueryParams, TraceRowDto } from '../../core/models/span.model';
import { StreamFrame } from '../../core/models/stream.model';

/**
 * THE SERVICE, STATUS AND HTTP FIELDS SHOW WHAT THE LIST IS SEARCHED BY. An address may name a status in
 * another case than the menu's, or a value the menu has no entry for: the list was searched by it
 * and the field was blank. The service field went blank without an address too: its menu is made of the
 * services of the traces found, so a search by one of them that found none took it off the menu.
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

describe('the fields of a search off the address', () => {
  async function bootAt(url: string, rows: () => Observable<StreamFrame<TraceRowDto>> = () => NEVER) {
    const asked: SpanQueryParams[] = [];
    const api: Partial<ApiService> = {
      streamTraceList:  ((p: SpanQueryParams) => { asked.push(p); return rows(); }) as any,
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of(['billing']) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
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
    await TestBed.inject(Router).navigateByUrl(url);
    const fixture = TestBed.createComponent(TracesComponent);
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    const [service, status, http] = [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLSelectElement>('.filter-bar .filter-select')];
    const shown = (s: HTMLSelectElement) => s.selectedOptions[0]?.textContent!.trim() ?? null;
    const entries = (s: HTMLSelectElement) => [...s.options].map(o => o.textContent!.trim());
    const apply = async () => { (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('.btn-apply')!.click(); await settle(); };
    const alerts = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('.tql-error[role=alert]')].map(e => e.textContent!.trim());
    const window = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLInputElement>('input[type=datetime-local]')]
      .map(i => i.value && new Date(i.value).toISOString());
    return { asked, service, status, http, shown, entries, settle, apply, alerts, window };
  }

  afterEach(() => TestBed.resetTestingModule());

  const STATUS_MENU = ['All statuses', 'OK', 'Error'];
  const HTTP_MENU = ['All HTTP', '2xx', '4xx', '5xx', '400', '401', '403', '404', '500', '502', '503'];

  it('a status in any case is the menu\'s own, or stands as one more entry', async () => {
    for (const [raw, sent, shown, extra, red] of [
      ['error', 'Error', 'Error', [], false], ['OK', 'Ok', 'OK', [], false], ['%20Error', 'Error', 'Error', [], false],
      ['unset', 'Unset', 'Unset', ['Unset'], false], ['abc', 'abc', 'abc', ['abc'], true],
      ['%20', undefined, 'All statuses', [], false], ['', undefined, 'All statuses', [], false],
    ] as const) {
      const p = await bootAt(`/?status=${raw}`);
      expect({ raw, sent: p.asked.at(-1)!.status, shown: p.shown(p.status), entries: p.entries(p.status), red: p.status.classList.contains('bad'), heard: p.status.getAttribute('aria-invalid') })
        .toEqual({ raw, sent, shown, entries: [...STATUS_MENU, ...extra], red, heard: red ? 'true' : null });
      TestBed.resetTestingModule();
    }
  });

  // Red is what the server refuses: TryReadHttpStatus takes 1xx to 5xx, in any case, and 100 to 599.
  it('an HTTP code the menu has no entry for stands as one more, red when the list refuses it', async () => {
    for (const [raw, red] of [
      ['418', false], ['3xx', false], ['1XX', false], ['100', false], ['599', false], ['404', false], ['5xx', false], ['', false],
      ['abc', true], ['600', true], ['099', true], ['6xx', true], ['0xx', true], ['50', true], ['5000', true], ['5x', true], ['x500', true],
    ] as const) {
      const p = await bootAt(`/?http=${raw}`);
      expect({ raw, sent: p.asked.at(-1)!.httpStatus, shown: p.shown(p.http), entries: p.entries(p.http), red: p.http.classList.contains('bad'), heard: p.http.getAttribute('aria-invalid') })
        .toEqual({ raw, sent: raw || undefined, shown: raw || 'All HTTP', entries: raw && !HTTP_MENU.includes(raw) ? [...HTTP_MENU, raw] : HTTP_MENU, red, heard: red ? 'true' : null });
      TestBed.resetTestingModule();
    }
    // Spaces around it are the address's: the list takes them off too.
    const p = await bootAt('/?http=%20500%20');
    expect([p.asked.at(-1)!.httpStatus, p.shown(p.http), p.entries(p.http)]).toEqual(['500', '500', HTTP_MENU]);
  });

  // The page writes the browser's own time; the server, which cannot know it, writes UTC into a notification's link.
  it('a window is the one the address names, in the browser\'s time or in UTC', async () => {
    const at = (text: string) => new Date(text).toISOString();
    for (const [from, to, sent] of [
      ['2027-01-01T07:10:30Z', '2027-01-01T07:15:31Z', ['2027-01-01T07:10:30.000Z', '2027-01-01T07:15:31.000Z']],
      ['2027-07-01T07:10:30Z', '2027-07-01T07:15:31Z', ['2027-07-01T07:10:30.000Z', '2027-07-01T07:15:31.000Z']],
      ['2027-01-01T07:10:30', '2027-01-01T07:15', [at('2027-01-01T07:10:30'), at('2027-01-01T07:15')]],
    ] as const) {
      const p = await bootAt(`/?svc=billing&range=custom&cfrom=${from}&cto=${to}`);
      expect([p.asked.at(-1)!.from, p.asked.at(-1)!.to]).toEqual(sent);
      expect(p.window()).toEqual(sent);                    // a field of the page is blank when it is given a time of another zone
      TestBed.resetTestingModule();
    }
  });

  it('what the list says of a value it refuses is said out loud', async () => {
    const p = await bootAt('/?http=abc', () => throwError(() => new Error('httpStatus "abc" is neither')));
    expect(p.alerts()).toEqual(['httpStatus "abc" is neither']);
  });

  it('a service the menu has no entry for stands as one more', async () => {
    for (const [raw, shown, extra] of [['payments', 'payments', ['payments']], ['billing', 'billing', []], ['', 'All services', []]] as const) {
      const p = await bootAt(`/?svc=${raw}`);
      expect({ raw, sent: p.asked.at(-1)!.service, shown: p.shown(p.service), entries: p.entries(p.service) })
        .toEqual({ raw, sent: raw || undefined, shown, entries: ['All services', 'billing', ...extra] });
      TestBed.resetTestingModule();
    }
  });

  it('a service picked from the traces found stays in the field when the search finds none', async () => {
    const end: StreamFrame<TraceRowDto> = { kind: 'end', end: { complete: true, reason: 'exhausted' } };
    const row: TraceRowDto = {
      traceId: 't', spanId: 's', name: 'op', serviceName: 'inventory', services: ['inventory'], status: 'Ok', httpMethod: '', httpPath: '',
      httpStatusCode: null, startTimeUnixNano: 1_700_000_000_000_000_000, durationNanos: 1, spanCount: 1, hasRoot: true,
    };
    let found: StreamFrame<TraceRowDto>[] = [{ kind: 'row', row }, end];
    const p = await bootAt('/', () => of(...found));
    expect(p.entries(p.service)).toEqual(['All services', 'billing', 'inventory']);

    p.service.value = 'inventory';
    p.service.dispatchEvent(new Event('change', { bubbles: true }));
    found = [end];
    await p.apply();
    expect([p.asked.at(-1)!.service, p.shown(p.service), p.entries(p.service)])
      .toEqual(['inventory', 'inventory', ['All services', 'billing', 'inventory']]);

    p.service.value = '';
    p.service.dispatchEvent(new Event('change', { bubbles: true }));
    await p.apply();
    expect([p.asked.at(-1)!.service, p.shown(p.service), p.entries(p.service)]).toEqual([undefined, 'All services', ['All services', 'billing']]);
  });

  it('the entry goes when another is picked', async () => {
    const p = await bootAt('/?status=abc&http=418');
    for (const [select, value] of [[p.status, 'Error'], [p.http, '500']] as const) {
      select.value = [...select.options].find(o => o.textContent!.trim() === value)!.value;
      select.dispatchEvent(new Event('change', { bubbles: true }));
    }
    await p.settle();
    expect([p.shown(p.status), p.entries(p.status), p.status.classList.contains('bad')]).toEqual(['Error', STATUS_MENU, false]);
    expect([p.shown(p.http), p.entries(p.http)]).toEqual(['500', HTTP_MENU]);
  });
});
