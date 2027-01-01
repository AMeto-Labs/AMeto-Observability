import { computed, effect, inject, untracked } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { patchState, signalStore, withComputed, withHooks, withMethods, withProps, withState } from '@ngrx/signals';
import { Subscription } from 'rxjs';

import { ViewPermission } from '../../../core/models/auth.model';
import { AiQueryDto, QueryField, QuerySourceName, QueryTableDto, SavedQueryDto } from '../../../core/models/query.model';
import { AuthService } from '../../../core/services/auth.service';
import { QueryService } from '../../../core/services/query.service';
import { SearchHistoryService } from '../../../core/services/search-history.service';
import {
  DEFAULT_PRESET, QUICK_RANGE_LABELS, TimePreset, customRangeLabel, endOfMinuteIso, isQuickRange, parseCustomDate, quickRangeStart,
} from '../../../shared/utils/time-range';
import { KnownFields, fieldsOf, readBy } from '../util/query-suggest';
import { mistakeAt, sourcesIn, sourcesOf } from '../util/query-text';

export type AnswerTab = 'table' | 'chart' | 'json';

/** A cell of the answer, by its place in it. */
export interface PickedCell { readonly row: number; readonly column: number }

interface FoundFields {
  readonly fields: readonly QueryField[];
  readonly state: 'none' | 'loading' | 'ready' | 'failed';
}
const NONE_YET: FoundFields = { fields: [], state: 'none' };

interface QueryState {
  text: string;
  preset: TimePreset;
  /** The custom bounds as `yyyy-MM-dd HH:mm`; `customTo` '' for "up to now". */
  customFrom: string;
  customTo: string;
  running: boolean;
  /** When the query that is running was sent, for its clock. */
  startedAt: number;
  answer: QueryTableDto | null;
  /** The text the answer is of: the editor may have moved on. */
  answeredText: string;
  /** From sending the query to having its answer, ms. */
  took: number;
  error: string | null;
  /** The place the error names, in the text that was sent. */
  mistake: { start: number; end: number; text: string } | null;
  tab: AnswerTab;
  picked: PickedCell | null;
  /** The fields that are there, by what has them; read when a query first names it. */
  found: Readonly<Record<QuerySourceName, FoundFields>>;
  saved: readonly SavedQueryDto[];
  /** The saved query in the editor, or one it was made from. */
  openId: string | null;
  /** The queries the AI saved for people. */
  fromAi: readonly AiQueryDto[];
  /** The one of those in the editor; never beside `openId`. */
  openAiId: string | null;
}

export const FIRST_QUERY = "select @t, @service, @mt\nfrom events\nwhere @l = 'Error'\norder by @t desc\nlimit 100";
/** For who may see the traces and not the logs. */
const FIRST_OF_SPANS = "select @t, @service, @name, @duration\nfrom spans\nwhere @status = 'Error'\norder by @t desc\nlimit 100";

/**
 * The Query page (design canvas, «Консоль запросов»): the text, the answer of its last run, and the
 * queries kept by name. The address holds the text and the window, so that it is a link to the query.
 */
export const QueryStore = signalStore(
  withState<QueryState>({
    text: '', preset: DEFAULT_PRESET, customFrom: '', customTo: '',
    running: false, startedAt: 0, answer: null, answeredText: '', took: 0, error: null, mistake: null,
    tab: 'table', picked: null,
    found: { events: NONE_YET, spans: NONE_YET }, saved: [], openId: null, fromAi: [], openAiId: null,
  }),
  withProps(() => ({
    history: inject(SearchHistoryService).forScope('query'),
    auth: inject(AuthService),
  })),
  withComputed(store => ({
    /** The fields by what has them; null for what the user may not see. */
    known: computed<KnownFields>(() => ({
      events: store.auth.can(ViewPermission.Logs)   ? store.found().events.fields : null,
      spans:  store.auth.can(ViewPermission.Traces) ? store.found().spans.fields  : null,
    })),
  })),
  withComputed(store => {
    const reads = computed(() => readBy(sourcesOf(store.text()), store.known()));
    return {
      /** What the query in the editor reads its rows from. */
      reads,
      /** The fields those rows have, and whether they are all known. */
      fields: computed(() => fieldsOf(store.known(), reads())),
      fieldsState: computed(() => {
        const statesOf = (sources: readonly QuerySourceName[]) => sources.filter(s => store.known()[s]).map(s => store.found()[s].state);
        // Those of a subquery are asked for again here too: there is no other place that says they are missing.
        if (statesOf([...reads(), ...sourcesIn(store.text())]).includes('failed')) return 'failed';
        return statesOf(reads()).some(s => s !== 'ready') ? 'loading' : 'ready';
      }),
      /** What the rows of the answer were read from. */
      answered: computed(() => readBy(sourcesOf(store.answeredText()), store.known())),
    };
  }),
  withComputed(store => ({
    open:   computed(() => store.saved().find(s => s.id === store.openId()) ?? null),
    openAi: computed(() => store.fromAi().find(q => q.id === store.openAiId()) ?? null),
    /** How the window reads on its button. */
    range: computed(() => {
      const preset = store.preset();
      if (preset !== 'custom') return QUICK_RANGE_LABELS[preset];
      const { text, extra } = customRangeLabel(parseCustomDate(store.customFrom()), parseCustomDate(store.customTo()));
      return extra ? `${text} · ${extra}` : text;
    }),
    /** The mistake while the editor still has the text it was found in. */
    marked: computed(() => {
      const mistake = store.mistake();
      return mistake && mistake.text === store.text() ? mistake : null;
    }),
  })),
  withComputed(store => ({
    changed: computed(() => { const open = store.open() ?? store.openAi(); return !!open && open.query !== store.text().trim(); }),
  })),
  withMethods(store => {
    const api    = inject(QueryService);
    const router = inject(Router);
    const route  = inject(ActivatedRoute);
    let running: Subscription | null = null;

    const windowOf = () => {
      const preset = store.preset();
      if (preset !== 'custom') return { from: quickRangeStart(preset).toISOString(), to: undefined };
      const from = parseCustomDate(store.customFrom());
      const to   = parseCustomDate(store.customTo());
      return { from: (from ?? quickRangeStart('1d', to ?? new Date())).toISOString(), to: to ? endOfMinuteIso(to) : undefined };
    };

    const addressOf = () => {
      const custom = store.preset() === 'custom';
      return {
        q:      store.text().trim() || null,
        preset: store.preset() === DEFAULT_PRESET ? null : store.preset(),
        from:   custom && store.customFrom() ? store.customFrom() : null,
        to:     custom && store.customTo()   ? store.customTo()   : null,
      };
    };

    const syncAddress = () => void router.navigate([], { relativeTo: route, queryParams: addressOf(), replaceUrl: true });

    function cancel(): void {
      running?.unsubscribe();
      running = null;
      patchState(store, { running: false });
    }

    function run(): void {
      const text = store.text();
      cancel();
      if (!text.trim()) return;
      syncAddress();
      const { from, to } = windowOf();
      const startedAt = performance.now();
      patchState(store, { running: true, startedAt, error: null, mistake: null });
      running = api.run(text, from, to).subscribe({
        next: answer => {
          running = null;
          patchState(store, {
            running: false, answer, answeredText: text, took: performance.now() - startedAt, picked: null,
          });
          store.history.record(text);
        },
        error: (e: Error) => {
          running = null;
          const place = mistakeAt(e.message, text);
          patchState(store, { running: false, error: e.message, mistake: place && { ...place, text } });
        },
      });
    }

    const keep = (saved: SavedQueryDto) => patchState(store, {
      saved: [...store.saved().filter(s => s.id !== saved.id), saved].sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })),
      openId: saved.id, openAiId: null,
    });
    /** The query of a list that is the text in the editor, as after a link. */
    const inEditor = (list: readonly { id: string; query: string }[]) => list.find(q => q.query === store.text().trim())?.id ?? null;

    return {
      /** The address of the query in the editor. */
      address: addressOf,
      run,
      cancel,
      setText(text: string): void { patchState(store, { text }); },
      /** Another query in place of the one in the editor, and its answer. */
      openText(text: string, openId: string | null = null): void {
        patchState(store, { text, openId, openAiId: null });
        run();
      },
      openFromAi(query: AiQueryDto): void {
        patchState(store, { text: query.query, openId: null, openAiId: query.id });
        run();
      },
      clear(): void {
        cancel();
        patchState(store, { text: '', openId: null, openAiId: null, answer: null, error: null, mistake: null, picked: null });
        syncAddress();
      },
      setPreset(preset: TimePreset): void { patchState(store, { preset }); run(); },
      applyRange(from: string, to: string): void {
        patchState(store, { preset: 'custom', customFrom: from, customTo: to });
        run();
      },
      setTab(tab: AnswerTab): void { patchState(store, { tab }); },
      pick(picked: PickedCell | null): void { patchState(store, { picked }); },

      /**
       * Reads the fields of what the text names, its subqueries too, where that has not been done. Those that could not be
       * read are asked for again only when the user says so: a letter typed is no reason to, and neither is their failure.
       */
      loadFields(again = false): void {
        const named = new Set([...store.reads(), ...sourcesIn(store.text())]);
        for (const of of named) {
          const state = store.found()[of].state;
          if (!store.known()[of] || !(state === 'none' || again && state === 'failed')) continue;
          const set = (found: FoundFields) => patchState(store, { found: { ...store.found(), [of]: found } });
          set({ fields: [], state: 'loading' });
          api.fields(of).subscribe({
            next:  fields => set({ fields, state: 'ready' }),
            error: () => set({ fields: [], state: 'failed' }),
          });
        }
      },
      loadSaved(): void {
        api.saved().subscribe({
          next:  saved => {
            const openId = store.openId() ?? inEditor(saved);
            patchState(store, { saved, openId, openAiId: openId ? null : store.openAiId() });
          },
          error: () => { /* the list stays as it is */ },
        });
      },
      loadFromAi(): void {
        api.fromAi().subscribe({
          next:  fromAi => patchState(store, { fromAi, openAiId: store.openId() ? null : store.openAiId() ?? inEditor(fromAi) }),
          error: () => { /* the list stays as it is */ },
        });
      },
      /** Takes a query of the AI's out of everybody's list. */
      removeFromAi(id: string): Promise<void> {
        return new Promise((done, fail) => api.deleteFromAi(id).subscribe({
          next: () => {
            patchState(store, { fromAi: store.fromAi().filter(q => q.id !== id), openAiId: store.openAiId() === id ? null : store.openAiId() });
            done();
          },
          error: fail,
        }));
      },
      /** Keeps the text under a name; the promise ends in the server's reason when it will not. */
      saveAs(name: string): Promise<void> {
        return new Promise((done, fail) => api.create(name, store.text().trim()).subscribe({ next: s => { keep(s); done(); }, error: fail }));
      },
      save(): Promise<void> {
        const open = store.open();
        if (!open) return Promise.reject(new Error('No saved query is open.'));
        return new Promise((done, fail) => api.update(open.id, open.name, store.text().trim()).subscribe({ next: s => { keep(s); done(); }, error: fail }));
      },
      rename(query: SavedQueryDto, name: string): Promise<void> {
        return new Promise((done, fail) => api.update(query.id, name, query.query).subscribe({
          next: s => { const open = store.openId(); keep(s); patchState(store, { openId: open }); done(); }, error: fail,
        }));
      },
      remove(id: string): Promise<void> {
        return new Promise((done, fail) => api.delete(id).subscribe({
          next: () => {
            patchState(store, { saved: store.saved().filter(s => s.id !== id), openId: store.openId() === id ? null : store.openId() });
            done();
          },
          error: fail,
        }));
      },

      restore(): void {
        const q      = route.snapshot.queryParamMap;
        const preset = q.get('preset');
        const custom = preset === 'custom' && !!parseCustomDate(q.get('from') ?? '');
        patchState(store, {
          text:       q.get('q') ?? (store.known().events ? FIRST_QUERY : FIRST_OF_SPANS),
          preset:     custom ? 'custom' : isQuickRange(preset) ? preset : DEFAULT_PRESET,
          customFrom: custom ? q.get('from')! : '',
          customTo:   custom ? q.get('to') ?? '' : '',
        });
        // A link is opened to see its answer; the first look at the page asks nothing by itself.
        if (q.get('q')) run();
      },
    };
  }),
  withHooks({
    onInit(store) {
      store.restore();
      store.loadSaved();
      store.loadFromAi();
      store.history.load();
      effect(() => {
        store.reads();
        store.text();
        untracked(() => store.loadFields());
      });
    },
    onDestroy(store) { store.cancel(); },
  }),
);

export type QueryStoreInstance = InstanceType<typeof QueryStore>;
