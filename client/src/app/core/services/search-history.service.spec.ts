import { TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { expect, it, vi } from 'vitest';
import { SearchHistoryDto } from '../models/search-history.model';
import { ApiService } from './api.service';
import { SearchHistoryService } from './search-history.service';

it('keeps newer log searches through a slow initial read and failed writes without reloading', () => {
  const initial = new Subject<SearchHistoryDto>();
  const first = new Subject<void>();
  const failed = throwError(() => new Error('offline'));
  const api = {
    getSearchHistory: vi.fn(() => initial),
    recordSearch: vi.fn().mockReturnValueOnce(first).mockReturnValue(of(undefined)),
    pinSearch: () => failed,
    deleteSearch: () => failed,
  };
  TestBed.configureTestingModule({ providers: [{ provide: ApiService, useValue: api }] });
  const history = TestBed.inject(SearchHistoryService).forScope('logs');
  history.load();
  history.record('first');
  history.record('second');
  initial.next({ pinned: ['saved'], recent: ['old'] });
  initial.complete();
  expect(history.recent()).toEqual(['second', 'first', 'old']);
  first.error(new Error('offline'));
  history.setPinned('second', true);
  history.remove('saved');
  expect(history.recent()).toEqual(['second', 'old']);
  expect(history.pinned()).toEqual(['saved']);
  expect(api.getSearchHistory).toHaveBeenCalledExactlyOnceWith('logs');
});
