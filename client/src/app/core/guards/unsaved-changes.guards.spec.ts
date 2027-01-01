import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRouteSnapshot, RouterStateSnapshot } from '@angular/router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { SettingsComponent } from '../../pages/settings/settings';
import { AuthService } from '../services/auth.service';
import { mayLeaveGuard } from './may-leave.guard';
import { settingsDeactivateGuard } from './settings-deactivate.guard';

/**
 * Leaving a page with something not saved asks first, while there is a session to save it under.
 * Signing out ends the session and then leads to the login page: "Cancel" would keep the user on a
 * page that can do nothing any more.
 */
describe('leaving a page with unsaved changes', () => {
  const session = signal(true);
  const asked = vi.fn(() => false);   // "Cancel"
  const route = {} as ActivatedRouteSnapshot, state = {} as RouterStateSnapshot;
  const settings = { isDirty: () => true, dirtyTabsList: () => ['retention'] } as unknown as SettingsComponent;

  const leaves: Record<string, () => unknown> = {
    'Settings':       () => settingsDeactivateGuard(settings, route, state, state),
    'the rule editor': () => mayLeaveGuard({ mayLeave: () => window.confirm() }, route, state, state),
  };

  beforeEach(() => {
    asked.mockClear();
    vi.stubGlobal('confirm', asked);
    TestBed.configureTestingModule({ providers: [{ provide: AuthService, useValue: { hasSession: session } }] });
  });
  afterEach(() => vi.unstubAllGlobals());

  it.each(Object.keys(leaves))('%s asks while signed in, and not once signed out', page => {
    session.set(true);
    expect(TestBed.runInInjectionContext(leaves[page])).toBe(false);
    expect(asked).toHaveBeenCalledTimes(1);

    session.set(false);
    expect(TestBed.runInInjectionContext(leaves[page])).toBe(true);
    expect(asked).toHaveBeenCalledTimes(1);
  });
});
