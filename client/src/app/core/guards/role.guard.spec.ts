import { Component, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { Route, Router, provideRouter } from '@angular/router';
import { beforeEach, describe, expect, it } from 'vitest';

import { routes } from '../../app.routes';
import { ALL_VIEW_PERMISSIONS, UserRole, ViewPermission } from '../models/auth.model';

@Component({ template: '' })
class BlankComponent {}

/** The app's own routes with their own guards, and nothing behind them: where an address leads, not what is there. */
const bare = (route: Route): Route => ({
  ...route,
  ...(route.loadComponent ? { loadComponent: undefined, component: BlankComponent } : {}),
  ...(route.children ? { children: route.children.map(bare) } : {}),
  canDeactivate: undefined,
});

/** Where the address leads a user who is signed in with this role and these view scopes. */
async function opened(url: string, role: UserRole, permissions = ALL_VIEW_PERMISSIONS as number): Promise<string> {
  localStorage.setItem('rd_token', 'token');
  localStorage.setItem('rd_token_exp', String(Date.now() + 600_000));
  localStorage.setItem('rd_role', role);
  localStorage.setItem('rd_perms', String(permissions));
  const router = TestBed.inject(Router);
  await router.navigateByUrl(url);
  return router.url;
}

describe('the pages of a role, by a direct link', () => {
  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        provideRouter(routes.map(bare)),
      ],
    });
  });

  it.each(['/settings', '/settings?tab=api-keys', '/settings?tab=users', '/settings/users/7', '/nodes'])(
    'a viewer who opens %s is on the first page they can see', async url => {
      expect(await opened(url, 'viewer')).toBe('/events');
    });

  it.each([
    [ViewPermission.Stats,   '/stats'],
    [ViewPermission.Traces,  '/traces'],
    [ViewPermission.Metrics, '/metrics'],
    [0,                      '/signals'],
  ])('with the scopes %i that page is %s', async (scopes, page) => {
    expect(await opened('/settings', 'viewer', scopes)).toBe(page);
  });

  it.each(['/settings', '/settings?tab=api-keys', '/nodes'])('a manager opens %s', async url => {
    expect(await opened(url, 'manager')).toBe(url);
  });

  // No scope of theirs decides it: the page is the role's.
  it('a manager who sees no signal at all opens Settings', async () => {
    expect(await opened('/settings', 'manager', 0)).toBe('/settings');
  });

  it('a manager who opens a user\'s page is in Settings', async () => {
    expect(await opened('/settings/users/7', 'manager')).toBe('/settings');
  });

  it.each(['/settings', '/settings?tab=users', '/settings/users/7', '/nodes'])('an administrator opens %s', async url => {
    expect(await opened(url, 'admin')).toBe(url);
  });

  // The pages every role has, so that the guard is seen to stand where it is meant to and nowhere else.
  it.each(['/events', '/query', '/stats', '/traces', '/metrics', '/signals', '/reference'])(
    'a viewer opens %s', async url => {
      expect(await opened(url, 'viewer')).toBe(url);
    });
});
