import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';

import { UserPreferencesService } from './user-preferences.service';

const OLD_KEY = 'Ameto-events-overview-custom-props';

/** The setting of the Events tab is gone, and what a browser kept of it goes the next time it is used. */
describe('UserPreferencesService, the setting that is gone', () => {
  beforeEach(() => {
    localStorage.clear();
    localStorage.setItem(OLD_KEY, '["orderId"]');
    localStorage.setItem('Ameto-events-drawer-width', '640');
    localStorage.setItem('Ameto-traces-span-detail-height', '300');
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  });
  afterEach(() => {
    vi.restoreAllMocks();
    localStorage.clear();
  });

  it('its value is removed, and the sizes of the panels stay', () => {
    const prefs = TestBed.inject(UserPreferencesService);
    expect(localStorage.getItem(OLD_KEY)).toBeNull();
    expect([prefs.drawerWidth(), prefs.spanDetailHeight()]).toEqual([640, 300]);
    expect(localStorage.getItem('Ameto-events-drawer-width')).toBe('640');
    expect(localStorage.getItem('Ameto-traces-span-detail-height')).toBe('300');
  });

  it('a storage that refuses does not stop the page', () => {
    const remove = vi.spyOn(Storage.prototype, 'removeItem').mockImplementation(() => { throw new DOMException('denied', 'SecurityError'); });
    const prefs = TestBed.inject(UserPreferencesService);
    expect(remove).toHaveBeenCalledWith(OLD_KEY);
    expect(prefs.drawerWidth()).toBe(640);
  });
});
