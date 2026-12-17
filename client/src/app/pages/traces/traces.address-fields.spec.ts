import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons, AlertCircle } from 'lucide-angular';
import { NEVER, of } from 'rxjs';
import { describe, it, expect, afterEach } from 'vitest';
import { TracesComponent } from './traces';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { SpanQueryParams } from '../../core/models/span.model';

/**
 * THE STATUS AND HTTP FIELDS SHOW WHAT THE LIST IS SEARCHED BY. An address may name a status in
 * another case than the menu's, or a value the menu has no entry for: the list was searched by it
 * and the field was blank.
 */
class NoopResizeObserver {
  observe(): void { /* no layout in jsdom */ }
  unobserve(): void { /* no-op */ }
  disconnect(): void { /* no-op */ }
}
(globalThis as any).ResizeObserver ??= NoopResizeObserver;

describe('the fields of a search off the address', () => {
  async function bootAt(url: string) {
    const asked: SpanQueryParams[] = [];
    const api: Partial<ApiService> = {
      streamTraceList:  ((p: SpanQueryParams) => { asked.push(p); return NEVER; }) as any,
      streamTraceQuery: () => NEVER as any,
      getTraceStats:    () => NEVER as any,
      getServiceNames:  () => of([]) as any,
      getSearchHistory: () => NEVER as any,
      recordSearch:     () => NEVER as any,
    };
    TestBed.configureTestingModule({
      imports: [TracesComponent],
      providers: [
        { provide: AuthService, useValue: { isAdmin: signal(false) } },
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, AlertCircle }) },
      ],
    });
    await TestBed.inject(Router).navigateByUrl(url);
    const fixture = TestBed.createComponent(TracesComponent);
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    await settle();
    const [, status, http] = [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLSelectElement>('.filter-bar .filter-select')];
    const shown = (s: HTMLSelectElement) => s.selectedOptions[0]?.textContent!.trim() ?? null;
    const entries = (s: HTMLSelectElement) => [...s.options].map(o => o.textContent!.trim());
    return { asked, status, http, shown, entries, settle };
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
      expect({ raw, sent: p.asked.at(-1)!.status, shown: p.shown(p.status), entries: p.entries(p.status), red: p.status.classList.contains('bad') })
        .toEqual({ raw, sent, shown, entries: [...STATUS_MENU, ...extra], red });
      TestBed.resetTestingModule();
    }
  });

  it('an HTTP code the menu has no entry for stands as one more', async () => {
    for (const [raw, shown, extra] of [['418', '418', ['418']], ['3xx', '3xx', ['3xx']], ['404', '404', []], ['5xx', '5xx', []], ['', 'All HTTP', []]] as const) {
      const p = await bootAt(`/?http=${raw}`);
      expect({ raw, sent: p.asked.at(-1)!.httpStatus, shown: p.shown(p.http), entries: p.entries(p.http), red: p.http.classList.contains('bad') })
        .toEqual({ raw, sent: raw || undefined, shown, entries: [...HTTP_MENU, ...extra], red: false });
      TestBed.resetTestingModule();
    }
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
