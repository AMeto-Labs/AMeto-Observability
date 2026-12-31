import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { EventsToolbarComponent } from './events-toolbar';
import { EventsStore } from '../../store/events.store';
import { ViewportService } from '../../../../core/services/viewport.service';
import { SearchHistoryService } from '../../../../core/services/search-history.service';
import { AuthService } from '../../../../core/services/auth.service';

/**
 * The Logs toolbar around the shared filter field: what it reads from the page's store and what
 * it asks of it — the text, Enter that searches, the phone's strip, the Alert button — and that the
 * suggestions, walked out of every loaded event, are read only while something shows them.
 */
describe('the Logs toolbar', () => {
  afterEach(() => TestBed.resetTestingModule());

  function setup(opts: { phone?: boolean; admin?: boolean } = {}) {
    const store = {
      filterInput: signal(''),
      filter: signal("@l = 'Error'"),
      setFilterInput: vi.fn((v: string) => store.filterInput.set(v)),
      applyFilter: vi.fn(), search: vi.fn(), canSearch: signal(true), resetAll: vi.fn(),
      live: signal(false), toggleLive: vi.fn(), isAggregation: signal(false), tailless: signal(null),
      signalsPanelOpen: signal(false), toggleSignalsPanel: vi.fn(), openFilterSheet: vi.fn(),
      restrictionCount: signal(0), allLevelsActive: signal(true), toggleAllLevels: vi.fn(), toggleLevel: vi.fn(),
      activeLevels: signal(new Set<string>()), levelCounts: signal<Record<string, number>>({}), totalCount: signal(0), allLevelsCount: signal(0), around: signal<unknown>(null),
      view: signal('events'), setView: vi.fn(),
      timePreset: signal('1d'),
      // Counted: the real one walks the properties of every loaded event.
      knownPropPaths: vi.fn(() => ['RequestPath', 'Elapsed']),
    };
    const history = { load: vi.fn(), pinned: signal<string[]>([]), recent: signal<string[]>([]), remove: vi.fn(), setPinned: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: EventsStore, useValue: store },
        { provide: ViewportService, useValue: { phone: signal(opts.phone ?? false) } },
        { provide: SearchHistoryService, useValue: { forScope: () => history } },
        { provide: AuthService, useValue: { isAdmin: signal(opts.admin ?? true) } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(EventsToolbarComponent);
    fixture.detectChanges();
    const el: HTMLElement = fixture.nativeElement;
    const area = el.querySelector('app-filter-field textarea') as HTMLTextAreaElement;
    return { fixture, store, el, area, history };
  }

  function type(area: HTMLTextAreaElement, text: string): void {
    area.value = text;
    area.setSelectionRange(text.length, text.length);
    area.dispatchEvent(new Event('input'));
  }

  function key(area: HTMLTextAreaElement, k: string, init: KeyboardEventInit = {}): void {
    area.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...init }));
  }

  it('writes what is typed to the store, and Enter searches', () => {
    const { fixture, store, area } = setup();
    type(area, "@l = 'Error' and RequestPath = '/pay'");
    fixture.detectChanges();
    expect(store.setFilterInput).toHaveBeenLastCalledWith("@l = 'Error' and RequestPath = '/pay'");

    key(area, 'Enter');
    expect(store.search).toHaveBeenCalledTimes(1);
  });

  it('lights Apply only while the field holds what the list was not asked with', () => {
    const { fixture, store, el, area } = setup();
    const apply = () => [...el.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Apply')!;
    store.filterInput.set("@l = 'Error'");
    fixture.detectChanges();
    expect(apply().classList.contains('pending')).toBe(false);

    type(area, "@l = 'Error' and Elapsed > 5");
    fixture.detectChanges();
    expect(apply().classList.contains('pending')).toBe(true);

    type(area, "@l = 'Error' ");                    // a space at the end asks nothing new
    fixture.detectChanges();
    expect(apply().classList.contains('pending')).toBe(false);

    // A look-around shows the applied filter, switched off: there is nothing to apply.
    type(area, 'Elapsed > 5');
    store.around.set({ scope: 'all' });
    fixture.detectChanges();
    expect(apply().classList.contains('pending')).toBe(false);
  });

  it('loads once on entry even when the mobile search regains focus', () => {
    const { area, history } = setup({ phone: true });
    expect(history.load).toHaveBeenCalledOnce();
    area.focus();
    area.blur();
    area.focus();
    expect(history.load).toHaveBeenCalledOnce();
  });

  it('opens pinned and recent searches with Ctrl+Space and replaces the full filter', () => {
    const { fixture, store, el, area, history } = setup();
    history.pinned.set(["@l = 'Warning'"]);
    history.recent.set(['Elapsed > 5']);
    type(area, "@l = 'Error' and Req");
    fixture.detectChanges();
    expect(history.load).toHaveBeenCalledOnce();
    key(area, ' ', { ctrlKey: true, code: 'Space' });
    fixture.detectChanges();
    key(area, 'Escape');
    fixture.detectChanges();
    key(area, ' ', { ctrlKey: true, code: 'Space' });
    fixture.detectChanges();
    expect(history.load).toHaveBeenCalledOnce();
    expect([...el.querySelectorAll('.suggest-item')].map(i => i.textContent?.trim()))
      .toEqual(["@l = 'Warning'", 'Elapsed > 5', 'RequestPath']);
    // The word being typed is what Enter would finish; the searches are above it.
    expect(el.querySelector('.suggest-item.active')?.textContent?.trim()).toBe('RequestPath');
    key(area, 'ArrowUp');
    key(area, 'Enter');
    fixture.detectChanges();
    expect(store.filterInput()).toBe('Elapsed > 5');
    expect(store.search).not.toHaveBeenCalled();
    expect(el.querySelector('.suggest-pop')).toBeNull();
    key(area, 'Enter');
    expect(store.search).toHaveBeenCalledOnce();
  });

  it('does not put a search from the history in place of typed text unless it was chosen', () => {
    const { fixture, store, el, area, history } = setup();
    history.recent.set(['Elapsed > 500']);
    key(area, ' ', { ctrlKey: true, code: 'Space' });
    type(area, 'Elapsed > 5');
    fixture.detectChanges();
    expect(el.querySelector('.suggest-item')?.textContent?.trim()).toBe('Elapsed > 500');
    expect(el.querySelector('.suggest-item.active')).toBeNull();
    key(area, 'Enter');
    fixture.detectChanges();
    expect(store.filterInput()).toBe('Elapsed > 5');
    expect(store.search).toHaveBeenCalledOnce();
    expect(el.querySelector('.suggest-pop')).toBeNull();
  });

  it('takes the newest search at once in an empty field', () => {
    const { store, area, history } = setup();
    history.recent.set(['Elapsed > 5']);
    key(area, ' ', { ctrlKey: true, code: 'Space' });
    key(area, 'Enter');
    expect(store.filterInput()).toBe('Elapsed > 5');
  });

  it('reads the suggestions only while the popup is open', () => {
    const { fixture, store, el, area } = setup();
    for (const text of ['@l', "@l = 'Error'", "@l = 'Error' and Req"]) {
      type(area, text);
      fixture.detectChanges();
    }
    expect(store.knownPropPaths).not.toHaveBeenCalled();

    key(area, ' ', { ctrlKey: true, code: 'Space' });
    fixture.detectChanges();
    expect(store.knownPropPaths).toHaveBeenCalled();
    expect([...el.querySelectorAll('.suggest-item')].map(i => i.textContent?.trim())).toEqual(['RequestPath']);

    key(area, 'Escape');
    fixture.detectChanges();
    store.knownPropPaths.mockClear();
    type(area, "@l = 'Error' and Re");
    fixture.detectChanges();
    expect(store.knownPropPaths).not.toHaveBeenCalled();
  });

  it('opens the rule editor with the applied filter from the Alert button, for an admin only', () => {
    const { fixture, el } = setup();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const alert = [...el.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Alert')!;
    alert.click();
    expect(navigate).toHaveBeenCalledWith(['/signals/rules/new'], { queryParams: { from: 'logs', q: "@l = 'Error'" } });
    fixture.destroy();
    TestBed.resetTestingModule();

    const viewer = setup({ admin: false });
    expect([...viewer.el.querySelectorAll('button')].some(b => b.textContent?.trim() === 'Alert')).toBe(false);
  });

  it('on a phone offers the properties in its strip while one is typed, and Enter searches and puts the keyboard down', () => {
    const { fixture, store, el, area } = setup({ phone: true });
    area.focus();
    fixture.detectChanges();
    type(area, "@l = 'Error' and Req");
    fixture.detectChanges();

    const chips = [...el.querySelectorAll('.ph-suggest [role=option]')].map(b => b.textContent?.trim());
    expect(chips).toEqual(['RequestPath']);

    key(area, 'Enter');
    expect(store.search).toHaveBeenCalledTimes(1);
    expect(document.activeElement).not.toBe(area);
  });
});
