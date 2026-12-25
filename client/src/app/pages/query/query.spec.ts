import { provideZonelessChangeDetection, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { QueryTableDto } from '../../core/models/query.model';
import { ViewPermission } from '../../core/models/auth.model';
import { AuthService } from '../../core/services/auth.service';
import { QueryService } from '../../core/services/query.service';
import { SearchHistoryService } from '../../core/services/search-history.service';
import { ViewportService } from '../../core/services/viewport.service';
import { QueryComponent } from './query';

const TRACE = 'ab12cd34'.repeat(4);
const TEXT  = 'select @tr, first(Body where has(Url)) as request, last(Body where has(Status)) as reply, max(ms) as ms\ngroup by @tr';
const ANSWER: QueryTableDto = {
  from: '', to: '', kind: 'groups', scanned: 4, more: false, partial: false, groupsFound: 1,
  columns: [{ name: '@tr', role: 'field' }, { name: 'request', role: 'field' }, { name: 'reply', role: 'field' }, { name: 'ms', role: 'value' }],
  rows: [[TRACE, '<Ask><Code>7</Code></Ask>', '<Reply><Code>13</Code></Reply>', 25]],
} as QueryTableDto;

/** The Query page as it is drawn: what a finger opens on a phone, and the tabs of the answer. */
describe('the Query page', () => {
  let fixture: ComponentFixture<QueryComponent>;
  let navigate: ReturnType<typeof vi.fn>;
  let may: ViewPermission;
  let address: Record<string, string>;
  const phone = signal(false);

  const el   = () => fixture.nativeElement as HTMLElement;
  const find = (selector: string) => el().querySelector<HTMLElement>(selector)!;
  const tap  = async (target: HTMLElement) => { target.click(); await fixture.whenStable(); };
  const button = (words: string) => Array.from(el().querySelectorAll<HTMLElement>('button')).find(b => b.textContent!.trim().startsWith(words))!;
  const open = async (onPhone: boolean) => {
    phone.set(onPhone);
    fixture = TestBed.createComponent(QueryComponent);
    await fixture.whenStable();
  };

  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    navigate = vi.fn(() => Promise.resolve(true));
    may      = ViewPermission.Logs | ViewPermission.Traces;
    address  = { q: TEXT, preset: '1d' };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: QueryService, useValue: { run: () => of(ANSWER), fields: () => of([]), saved: () => of([]) } },
        { provide: SearchHistoryService, useValue: { forScope: () => ({ load: vi.fn(), record: vi.fn(), remove: vi.fn(), recent: signal([]) }) } },
        { provide: AuthService, useValue: { can: (scope: ViewPermission) => (may & scope) === scope, hasPermission: () => true } },
        { provide: ViewportService, useValue: { phone, tablet: signal(false), coarse: phone } },
        { provide: Router, useValue: { navigate } },
        { provide: ActivatedRoute, useValue: { snapshot: { get queryParamMap() { return convertToParamMap(address); } } } },
      ],
    });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  });

  it('opens on a phone the value under the finger, and past the values the first document', async () => {
    await open(true);
    const values = Array.from(el().querySelectorAll<HTMLElement>('.q-card-v'));
    await tap(values[1]);
    expect(find('.qv-name').textContent).toBe('reply');
    expect(find('.qv-row').textContent).toBe('trace ab12cd34…cd34');
    expect(find('app-query-value .dv-value').textContent).toBe('13');

    await tap(find('.qv-head .qv-icon'));
    await tap(values[2]);
    expect(find('.qv-name').textContent).toBe('ms');

    await tap(find('.qv-head .qv-icon'));
    await tap(find('.q-card-head'));
    expect(find('.qv-name').textContent).toBe('request');
  });

  it('shows a node\'s menu without a hover where there is none', async () => {
    await open(true);
    await tap(find('.q-card-head'));
    expect(find('app-query-value').classList).toContain('touch');
  });

  it('puts a node back into the query from the sheet of a phone', async () => {
    await open(true);
    await tap(el().querySelectorAll<HTMLElement>('.q-card-v')[1]);
    await tap(find('app-query-value [aria-label="Code actions"]'));
    await tap(Array.from(document.querySelectorAll<HTMLElement>('.bs-act')).find(b => b.textContent!.includes('Only rows'))!);
    const last = navigate.mock.lastCall![1] as { queryParams: { q: string } };
    expect(last.queryParams.q).toContain(`where @tr in (select @tr where (has(Status)) and fromXml(Body, '/Reply/Code') = '13')`);
  });

  it('opens every row of the JSON tab', async () => {
    await open(false);
    await tap(button('JSON'));
    expect(Array.from(el().querySelectorAll('.q-json .jv-key')).map(k => k.textContent)).toEqual(['@tr', 'request', 'reply', 'ms']);
  });

  it('names what the answer was read from', async () => {
    await open(false);
    expect(find('.q-count').textContent).toContain('4 events read');

    address = { q: 'select @tr, @name from spans' };
    await open(false);
    expect(find('.q-count').textContent).toContain('4 spans read');
    expect(el().querySelector('app-query-side')!.textContent).toContain('@duration');

    address = { q: 'select @tr from events, spans group by @tr' };
    await open(false);
    expect(find('.q-count').textContent).toContain('4 events and spans read');
  });

  it('sends no one to the logs who may not see them', async () => {
    may = ViewPermission.Traces;
    await open(true);
    await tap(find('.q-card-head'));
    expect(button('Events of this trace')).toBeUndefined();
    expect(button('Open trace')).toBeDefined();
  });

  it('goes from a value to the events of its trace', async () => {
    await open(true);
    await tap(find('.q-card-head'));
    await tap(button('Events of this trace'));
    expect(navigate.mock.lastCall).toEqual([['/events'], { queryParams: { filter: `@tr = '${TRACE}'`, preset: '1d' } }]);
  });
});
