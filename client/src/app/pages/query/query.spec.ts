import { provideZonelessChangeDetection, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { AiQueryDto, QueryTableDto, SavedQueryDto } from '../../core/models/query.model';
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
  let admin: boolean;
  let saved: SavedQueryDto[];
  let fromAi: AiQueryDto[];
  let api: Record<'run' | 'create' | 'deleteFromAi', ReturnType<typeof vi.fn>>;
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
    admin    = false;
    saved    = [];
    fromAi   = [];
    api      = {
      run: vi.fn(() => of(ANSWER)),
      create: vi.fn((name: string, query: string) => of({ id: 'mine', name, query, updatedAt: '' })),
      deleteFromAi: vi.fn(() => of(undefined)),
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: QueryService, useFactory: () => ({ ...api, fields: () => of([]), saved: () => of(saved), fromAi: () => of(fromAi) }) },
        { provide: SearchHistoryService, useValue: { forScope: () => ({ load: vi.fn(), record: vi.fn(), remove: vi.fn(), recent: signal([]) }) } },
        { provide: AuthService, useValue: { can: (scope: ViewPermission) => (may & scope) === scope, hasPermission: () => true, isAdmin: () => admin } },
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

  describe('the queries an AI saved', () => {
    const at = new Date();
    at.setHours(10, 42, 0, 0);
    const AI: AiQueryDto[] = [
      { id: 'a1', name: 'Slowest payments', query: 'select max(Elapsed) as Longest from events', profile: 'Payments bot', savedAt: at.toISOString() },
      { id: 'a2', name: 'Errors by hour', query: "select count(*) from events where @l = 'Error'", profile: 'Support bot', savedAt: '2026-12-02T08:00:00Z' },
    ];
    const side  = () => Array.from(el().querySelectorAll<HTMLElement>('app-query-side section')).find(s => s.textContent!.trim().startsWith('From AI'));
    const items = () => Array.from(side()!.querySelectorAll<HTMLElement>('.qs-item'));

    it('are a list of their own, and are not there when there are none', async () => {
      await open(false);
      expect(side()).toBeUndefined();

      fromAi = AI;
      await open(false);
      expect(items().map(i => i.textContent!.trim())).toEqual(['Slowest payments', 'Errors by hour']);
      // It is everybody's list: who is no admin takes nothing out of it.
      expect(side()!.querySelector('.qs-drop')).toBeNull();
      expect(find('.q-from')).toBeNull();
      expect(button('Save a copy')).toBeUndefined();
    });

    it('run when they are opened, say whose they are, and are saved as one\'s own', async () => {
      fromAi = AI;
      await open(false);
      await tap(items()[0]);
      expect(api.run.mock.lastCall![0]).toBe(AI[0].query);
      expect(find('.q-name-text').textContent).toBe('Slowest payments');
      expect(find('.q-from').textContent).toBe('from Payments bot · today 10:42');
      expect(items()[0].classList).toContain('on');

      await tap(button('Save a copy'));
      const name = document.querySelector<HTMLInputElement>('#q-name')!;
      expect(name.value).toBe('Slowest payments');
      name.form!.requestSubmit();
      await fixture.whenStable();
      expect(api.create).toHaveBeenCalledWith('Slowest payments', AI[0].query);
      // The copy is what is open now: what is saved next goes over it.
      expect(find('.q-from')).toBeNull();
      expect(items()[0].classList).not.toContain('on');
      expect(button('Save a copy')).toBeUndefined();
    });

    it('open from a link as what they are, unless the user has the same query', async () => {
      fromAi  = AI;
      address = { q: AI[1].query };
      await open(false);
      expect(find('.q-from').textContent).toBe('from Support bot · 2 Dec 2026');

      saved = [{ id: 's1', name: 'Mine', query: AI[1].query, updatedAt: '' }];
      await open(false);
      expect(find('.q-name-text').textContent).toBe('Mine');
      expect(find('.q-from')).toBeNull();
    });

    it('are taken out of the list by an admin, and the text stays in the editor', async () => {
      admin  = true;
      fromAi = AI;
      await open(false);
      await tap(items()[0]);
      await tap(side()!.querySelector<HTMLElement>('.qs-drop')!);
      expect(api.deleteFromAi).toHaveBeenCalledWith('a1');
      expect(items().map(i => i.textContent!.trim())).toEqual(['Errors by hour']);
      expect(find('.q-notice').textContent).toBe('Removed “Slowest payments” for everybody. Its text is still in the editor.');
      expect(find('.q-name-text').textContent).toBe('New query');
      expect(el().querySelector<HTMLTextAreaElement>('app-query-editor textarea')!.value).toBe(AI[0].query);
    });

    it('are in the menu of a phone', async () => {
      fromAi = AI;
      await open(true);
      await tap(find('.q-pick'));
      const menu = document.querySelector<HTMLElement>('.q-menu')!;
      expect(menu.querySelector('h3')!.textContent).toBe('From AI');
      await tap(Array.from(menu.querySelectorAll<HTMLElement>('button')).find(b => b.textContent!.includes('Errors by hour'))!);
      expect(find('.q-pick .q-name-text').textContent).toBe('Errors by hour');
      await tap(find('.q-pick'));
      expect(Array.from(document.querySelectorAll('.q-menu button')).some(b => b.textContent!.includes('Save a copy…'))).toBe(true);
    });
  });

  it('goes from a value to the events of its trace', async () => {
    await open(true);
    await tap(find('.q-card-head'));
    await tap(button('Events of this trace'));
    expect(navigate.mock.lastCall).toEqual([['/events'], { queryParams: { filter: `@tr = '${TRACE}'`, preset: '1d' } }]);
  });
});
