import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { Observable, Subject, of, throwError } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { ViewPermission } from '../../../core/models/auth.model';
import { QueryField, QuerySourceName, QueryTableDto, SavedQueryDto } from '../../../core/models/query.model';
import { AuthService } from '../../../core/services/auth.service';
import { QueryService } from '../../../core/services/query.service';
import { SearchHistoryService } from '../../../core/services/search-history.service';
import { QueryStore } from './query.store';

const ANSWER: QueryTableDto = {
  from: '', to: '', kind: 'rows', columns: [{ name: '@tr', role: 'field' }], rows: [['x']], scanned: 1, more: false, partial: false,
};
const saved = (id: string, name: string, query: string): SavedQueryDto => ({ id, name, query, updatedAt: '' });

/** The Query page's state: what is asked, what came back, and which of the kept queries is open. */
describe('the Query page store', () => {
  afterEach(() => TestBed.resetTestingModule());

  const ALL = ViewPermission.Logs | ViewPermission.Traces;
  function open(address: Record<string, string> = {}, mine: SavedQueryDto[] = [], may: ViewPermission = ALL) {
    const asked: { q: string; from: string; to?: string; answer: Subject<QueryTableDto>; stopped: boolean }[] = [];
    const api = {
      run: vi.fn((q: string, from: string, to?: string) => {
        const one = { q, from, to, answer: new Subject<QueryTableDto>(), stopped: false };
        asked.push(one);
        return one.answer.pipe();
      }),
      fields: vi.fn((source: QuerySourceName): Observable<readonly QueryField[]> => of([{ path: `of ${source}`, type: 'text', share: 1, document: null, samples: null }])),
      saved:  () => of(mine),
      fromAi: () => of([]),
      create: vi.fn((name: string, query: string) => of(saved('new', name, query))),
      update: vi.fn((id: string, name: string, query: string) => of(saved(id, name, query))),
      delete: vi.fn(() => of(undefined as void)),
    };
    const history  = { load: vi.fn(), record: vi.fn() };
    const navigate = vi.fn((..._: unknown[]) => Promise.resolve(true));
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), QueryStore,
        { provide: QueryService, useValue: api },
        { provide: SearchHistoryService, useValue: { forScope: () => history } },
        { provide: AuthService, useValue: { can: (scope: ViewPermission) => (may & scope) === scope } },
        { provide: Router, useValue: { navigate } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(address) } } },
      ],
    });
    return { store: TestBed.inject(QueryStore), asked, api, history, address: () => (navigate.mock.lastCall![1] as { queryParams: Record<string, string | null> }).queryParams };
  }

  it('asks nothing by itself on a first look, and a link\'s query at once', () => {
    expect(open().asked).toHaveLength(0);
    TestBed.resetTestingModule();
    const linked = open({ q: 'select @tr from events', preset: '7d' });
    expect(linked.asked.map(a => a.q)).toEqual(['select @tr from events']);
    expect(Date.now() - Date.parse(linked.asked[0].from)).toBeGreaterThan(6.9 * 86_400_000);
    expect(linked.address()).toEqual({ q: 'select @tr from events', preset: '7d', from: null, to: null });
  });

  it('takes a link\'s own window', () => {
    const { store, asked } = open({ q: 'from events', preset: 'custom', from: '2026-10-01 09:00', to: '2026-10-01 10:00' });
    expect(store.preset()).toBe('custom');
    expect(Date.parse(asked[0].to!) - Date.parse(asked[0].from)).toBeGreaterThanOrEqual(3_600_000);
  });

  it('shows the answer with the text it is of, and remembers the query', () => {
    const { store, asked, history } = open();
    store.openText('select @tr from events');
    expect(store.running()).toBe(true);
    store.setText('select @tr from events limit');
    asked[0].answer.next(ANSWER);
    expect([store.running(), store.answer(), store.answeredText()]).toEqual([false, ANSWER, 'select @tr from events']);
    expect(history.record).toHaveBeenCalledWith('select @tr from events');
  });

  it('drops the question before when another is asked, and on cancel', () => {
    const { store, asked } = open();
    store.openText('select A from events');
    store.openText('select B from events');
    expect(asked[0].answer.observed).toBe(false);
    asked[0].answer.next({ ...ANSWER, scanned: 99 });
    expect(store.answer()).toBeNull();
    store.cancel();
    expect([asked[1].answer.observed, store.running()]).toEqual([false, false]);
  });

  it('marks a mistake while the text it is in stands, and keeps the answer before it', () => {
    const { store, asked, history } = open();
    store.openText('select @tr from events');
    asked[0].answer.next(ANSWER);
    store.openText('select A from logs');
    asked[1].answer.error(new Error("Unknown source 'logs' at pos 14: a query reads from events."));
    expect(store.marked()).toMatchObject({ start: 14, end: 18 });
    expect(store.answer()).toBe(ANSWER);
    expect(history.record).toHaveBeenCalledTimes(1);
    store.setText('select A from event');
    expect(store.marked()).toBeNull();
  });

  it('knows which kept query is open, and that it was changed', async () => {
    const { store, api } = open({ q: 'select A from events' }, [saved('1', 'Mine', 'select A from events')]);
    expect([store.open()?.name, store.changed()]).toEqual(['Mine', false]);
    store.setText('select B from events');
    expect(store.changed()).toBe(true);
    await store.save();
    expect(api.update).toHaveBeenCalledWith('1', 'Mine', 'select B from events');
    expect([store.saved()[0].query, store.changed()]).toEqual(['select B from events', false]);
  });

  it('keeps a query under a name, in the order of the names, and says why it will not', async () => {
    const { store, api } = open({}, [saved('1', 'alpha', 'a'), saved('2', 'Gamma', 'g')]);
    store.setText(' select A from events ');
    await store.saveAs('Beta');
    expect(api.create).toHaveBeenCalledWith('Beta', 'select A from events');
    expect(store.saved().map(s => s.name)).toEqual(['alpha', 'Beta', 'Gamma']);
    expect(store.open()?.name).toBe('Beta');
    api.create.mockReturnValueOnce(throwError(() => new Error("You already have a query called 'Beta'.")));
    await expect(store.saveAs('Beta')).rejects.toThrow('already have');
  });

  it('reads the fields of a source when a query first names it', () => {
    const { store, api } = open();
    TestBed.tick();
    expect(api.fields.mock.calls).toEqual([['events']]);
    expect(store.fields().logged.map(f => f.path)).toEqual(['of events']);

    store.setText('from events where @tr in (select @tr from spans where @status = 1)');
    TestBed.tick();
    expect(api.fields.mock.calls).toEqual([['events'], ['spans']]);
    // Those of the subquery are for the suggestions; the list is of the rows.
    expect(store.fields().logged.map(f => f.path)).toEqual(['of events']);
    store.setText('from spans, events');
    TestBed.tick();
    expect(store.fields().logged.map(f => f.path)).toEqual(['of spans', 'of events']);
    expect([api.fields.mock.calls.length, store.fieldsState()]).toEqual([2, 'ready']);
  });

  it('asks again for fields that could not be read only when it is told to', () => {
    const { store, api } = open({ q: 'from spans' });
    api.fields.mockReturnValueOnce(throwError(() => new Error('busy')));
    TestBed.tick();
    expect([store.fieldsState(), api.fields.mock.calls.length]).toEqual(['failed', 1]);
    store.setText('from spans limit 1');
    TestBed.tick();
    expect(api.fields).toHaveBeenCalledTimes(1);
    store.loadFields(true);
    expect([store.fieldsState(), api.fields.mock.calls.length]).toEqual(['ready', 2]);
  });

  it('asks once for fields that cannot be read when the query names what its user may not see too', async () => {
    for (const [may, q] of [
      [ViewPermission.Traces, 'from events, spans'], [ViewPermission.Traces, 'from spans where @tr in (select @tr from events where A = 1)'],
      [ViewPermission.Logs,   'from events where @tr in (select @tr from spans where A = 1)'], [ALL, 'from events, spans'],
    ] as const) {
      const { store, api } = open({ q }, [], may);
      const failures: Subject<readonly QueryField[]>[] = [];
      api.fields.mockImplementation(() => { const one = new Subject<readonly QueryField[]>(); failures.push(one); return one; });
      for (let i = 0; i < 10; i++) {
        TestBed.tick();
        failures.forEach(f => f.error(new Error('busy')));
      }
      expect([store.fieldsState(), failures.length], `${may} ${q}`).toEqual(['failed', may === ALL ? 2 : 1]);
      TestBed.resetTestingModule();
    }
  });

  it('asks again for the fields of a subquery too', () => {
    const { store, api } = open({ q: 'from events' });
    TestBed.tick();
    api.fields.mockReturnValueOnce(throwError(() => new Error('busy')));
    store.setText('from events where @tr in (select @tr from spans where A = 1)');
    TestBed.tick();
    expect(store.fieldsState()).toBe('failed');
    store.loadFields(true);
    expect([store.fieldsState(), api.fields.mock.calls]).toEqual(['ready', [['events'], ['spans'], ['spans']]]);
  });

  it('starts from what its user may see, and asks for nothing else', () => {
    const { store, api } = open({}, [], ViewPermission.Traces);
    TestBed.tick();
    expect(store.text()).toContain('from spans');
    expect([store.known().events, api.fields.mock.calls]).toEqual([null, [['spans']]]);
    store.setText('from events');
    TestBed.tick();
    expect([store.fieldsState(), api.fields.mock.calls.length]).toEqual(['ready', 1]);
  });

  it('forgets a query that was removed, and leaves its text', async () => {
    const { store, api } = open({ q: 'a' }, [saved('1', 'Mine', 'a')]);
    api.delete.mockReturnValueOnce(throwError(() => new Error('The server cannot be reached.')));
    await expect(store.remove('1')).rejects.toThrow('cannot be reached');
    expect(store.open()?.name).toBe('Mine');
    await store.remove('1');
    expect([store.saved(), store.open(), store.text()]).toEqual([[], null, 'a']);
  });
});
