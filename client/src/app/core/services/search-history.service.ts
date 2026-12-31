import { Injectable, Signal, inject, signal } from '@angular/core';
import type { Observable } from 'rxjs';
import { SearchHistoryDto, SearchScope } from '../models/search-history.model';
import { ApiService } from './api.service';

const RECENT_MAX = 10;
const PINNED_MAX = 5;

/** One page's view of the history: the whole surface a host component needs. */
export interface ScopedSearchHistory {
  readonly pinned: Signal<string[]>;
  readonly recent: Signal<string[]>;
  load(): void;
  record(query: string): void;
  setPinned(query: string, pinned: boolean): void;
  remove(query: string): void;
}

/**
 * Per-user saved-search state (pinned + recent), backed by the server
 * (`/api/search-history`). Mutations update the local signals optimistically and
 * the Events toolbar loads once per visit. Other pages load on panel open.
 *
 * State is kept **per scope** because this is one root singleton serving several
 * pages: with a single pair of signals, a Traces panel opening would overwrite the
 * signals the Events panel was showing, and a Metrics `record` would push a PromQL
 * expression into the logs list — the histories silently merged in the UI even
 * though the server keeps them apart. {@link forScope} hands each page its own
 * cached view instead.
 */
@Injectable({ providedIn: 'root' })
export class SearchHistoryService {
  private api = inject(ApiService);

  private readonly views = new Map<SearchScope, ScopedSearchHistory>();

  /** The (cached) view for one page; repeat calls for a scope return the same object. */
  forScope(scope: SearchScope): ScopedSearchHistory {
    let view = this.views.get(scope);
    if (!view) {
      view = this.createView(scope);
      this.views.set(scope, view);
    }
    return view;
  }

  private createView(scope: SearchScope): ScopedSearchHistory {
    const api = this.api;
    const _pinned = signal<string[]>([]);
    const _recent = signal<string[]>([]);

    /** Move-to-front with dedupe and cap — the one shape every optimistic list edit here takes. */
    const bump = (list: string[], q: string, max: number): string[] =>
      [q, ...list.filter(x => x !== q)].slice(0, max);

    // Replay edits made while the initial read or an earlier write is still pending.
    // Failed writes drop out without discarding newer searches or issuing another logs GET.
    type Edit = (state: SearchHistoryDto) => SearchHistoryDto;
    const edits: { apply: Edit; done: boolean }[] = [];
    let base: SearchHistoryDto = { pinned: [], recent: [] };
    let loading = false;
    let generation = 0;

    const render = () => {
      while (!loading && edits[0]?.done) base = edits.shift()!.apply(base);
      const view = edits.reduce((state, edit) => edit.apply(state), base);
      _pinned.set(view.pinned);
      _recent.set(view.recent);
    };

    const load = (): void => {
      const current = ++generation;
      loading = true;
      api.getSearchHistory(scope).subscribe({
        next: h => {
          if (current !== generation) return;
          base = { pinned: h.pinned ?? [], recent: h.recent ?? [] };
          loading = false;
          render();
        },
        error: () => {
          if (current !== generation) return;
          loading = false;
          render();
        },
      });
    };

    const update = (request: Observable<void>, apply: Edit) => {
      const edit = { apply, done: false };
      edits.push(edit);
      render();
      request.subscribe({
        complete: () => { edit.done = true; render(); },
        error: () => {
          edits.splice(edits.indexOf(edit), 1);
          render();
          if (scope !== 'logs') load();
        },
      });
    };

    return {
      pinned: _pinned.asReadonly(),
      recent: _recent.asReadonly(),
      load,

      record(query: string): void {
        const q = query.trim();
        if (!q) return;
        update(api.recordSearch(q, scope), state => state.pinned.includes(q) ? state :
          { pinned: state.pinned, recent: bump(state.recent, q, RECENT_MAX) });
      },

      setPinned(query: string, pinned: boolean): void {
        const q = query.trim();
        if (!q) return;
        update(api.pinSearch(q, pinned, scope), state => ({
          pinned: pinned ? bump(state.pinned, q, PINNED_MAX) : state.pinned.filter(x => x !== q),
          recent: pinned ? state.recent.filter(x => x !== q) : bump(state.recent, q, RECENT_MAX),
        }));
      },

      remove(query: string): void {
        const q = query.trim();
        if (!q) return;
        update(api.deleteSearch(q, scope), state => ({
          pinned: state.pinned.filter(x => x !== q),
          recent: state.recent.filter(x => x !== q),
        }));
      },
    };
  }
}
