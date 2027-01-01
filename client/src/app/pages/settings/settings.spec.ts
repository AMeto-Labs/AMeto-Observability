import { Component, provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { By } from '@angular/platform-browser';
import { ActivatedRoute, Route, Router, convertToParamMap, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { BehaviorSubject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { routes } from '../../app.routes';
import { AuthService } from '../../core/services/auth.service';
import { ALL_VIEW_PERMISSIONS, UserRole, ViewPermission } from '../../core/models/auth.model';
import { UsersSectionComponent } from './sections/users-section/users-section';
import { SettingsComponent } from './settings';
import { SettingsTabId } from './settings-tab';

const TABS: Record<'manager' | 'admin', string[]> = {
  manager: ['Dashboards', 'API Keys'],
  admin:   ['Dashboards', 'Retention', 'Users', 'API Keys', 'AI / MCP', 'Updates'],
};
const SECTIONS: Record<'manager' | 'admin', string[]> = {
  manager: ['app-dashboards-section', 'app-api-keys-section'],
  // AI / MCP is loaded the first time its tab is opened.
  admin:   ['app-dashboards-section', 'app-retention-section', 'app-users-section',
            'app-api-keys-section', 'app-updates-section'],
};

describe('Settings, by role', () => {
  const address = new BehaviorSubject(convertToParamMap({}));

  beforeEach(async () => {
    localStorage.clear();
    address.next(convertToParamMap({}));
    await TestBed.configureTestingModule({
      imports: [SettingsComponent],   // compiled ahead: it defers its AI / MCP section
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: ActivatedRoute, useValue: { queryParamMap: address } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    }).compileComponents();
  });

  async function shown(role: UserRole, tab?: string): Promise<ComponentFixture<SettingsComponent>> {
    localStorage.setItem('rd_role', role);
    if (tab) address.next(convertToParamMap({ tab }));
    const f = TestBed.createComponent(SettingsComponent);
    await f.whenStable();
    return f;
  }

  const page     = (f: ComponentFixture<SettingsComponent>) => f.nativeElement as HTMLElement;
  const tabs     = (f: ComponentFixture<SettingsComponent>) => [...page(f).querySelectorAll('.settings-tab')].map(t => t.textContent!.trim());
  const sections = (f: ComponentFixture<SettingsComponent>) =>
    [...page(f).querySelector('.settings-content')!.children].map(s => s.tagName.toLowerCase());
  const open     = (f: ComponentFixture<SettingsComponent>) =>
    [...page(f).querySelectorAll<HTMLElement>('.settings-content > *')].filter(s => !s.hidden).map(s => s.tagName.toLowerCase());

  it.each(['manager', 'admin'] as const)('a %s has the tabs of the role, and only their sections are on the page', async role => {
    const f = await shown(role);
    expect(tabs(f)).toEqual(TABS[role]);
    expect(sections(f)).toEqual(SECTIONS[role]);
    expect(open(f)).toEqual(['app-dashboards-section']);
  });

  it('a manager\'s page asks the server for what is a manager\'s and for nothing else', async () => {
    await shown('manager');
    const asked = TestBed.inject(HttpTestingController).match(() => true).map(r => r.request.url);
    expect(asked.sort()).toEqual(['/api/auth/keys', '/api/diagnostics']);
  });

  it.each<SettingsTabId>(['retention', 'users', 'ai-mcp', 'updates'])(
    'the address of the tab %s leads a manager to their first one', async tab => {
      const f = await shown('manager', tab);
      expect(open(f)).toEqual(['app-dashboards-section']);
      expect(page(f).querySelector('.settings-tab.active')!.textContent!.trim()).toBe('Dashboards');
      const asked = TestBed.inject(HttpTestingController).match(() => true).map(r => r.request.url);
      expect(asked.sort()).toEqual(['/api/auth/keys', '/api/diagnostics']);
    });

  it('the address of a tab the role has opens it, and one there is not opens the first', async () => {
    const f = await shown('manager', 'api-keys');
    expect(open(f)).toEqual(['app-api-keys-section']);

    address.next(convertToParamMap({ tab: 'diagnostics' }));
    await f.whenStable();
    expect(open(f)).toEqual(['app-dashboards-section']);
  });

  it.each(['manager', 'admin'] as const)('an old link to the Events tab, which is gone, opens the first tab: %s', async role => {
    const f = await shown(role, 'events');
    expect(tabs(f)).toEqual(TABS[role]);
    expect(open(f)).toEqual(['app-dashboards-section']);
    expect(page(f).querySelector('.settings-tab.active')!.textContent!.trim()).toBe('Dashboards');
  });

  it('a tab is opened by a click, and by the address after it', async () => {
    const f = await shown('admin', 'users');
    expect(open(f)).toEqual(['app-users-section']);

    [...page(f).querySelectorAll<HTMLButtonElement>('.settings-tab')].find(t => t.textContent!.trim() === 'Retention')!.click();
    await f.whenStable();
    expect(open(f)).toEqual(['app-retention-section']);

    address.next(convertToParamMap({ tab: 'updates' }));
    await f.whenStable();
    expect(open(f)).toEqual(['app-updates-section']);
  });

  it('a role taken away while the page is open takes its tabs and sections with it', async () => {
    const f = await shown('admin', 'retention');
    const http = TestBed.inject(HttpTestingController);
    http.match(() => true);   // what an administrator's page asked for

    TestBed.inject(AuthService).refresh().subscribe();
    http.expectOne('/api/auth/refresh').flush({ token: 'token', expiresIn: 900, role: 'manager', permissions: 15 });
    await f.whenStable();

    expect(tabs(f)).toEqual(TABS.manager);
    expect(sections(f)).toEqual(SECTIONS.manager);
    expect(open(f)).toEqual(['app-dashboards-section']);
  });
});

@Component({ template: '' })
class BlankComponent {}

/** The app's own routes and guards, with Settings where it is and nothing behind the other addresses. */
const aroundSettings = (route: Route, parent = ''): Route => ({
  ...route,
  ...(route.loadComponent
    ? { loadComponent: undefined, component: parent === 'settings' && route.path === '' ? SettingsComponent : route.children ? undefined : BlankComponent }
    : {}),
  ...(route.children ? { children: route.children.map(child => aroundSettings(child, route.path)) } : {}),
});

describe('Settings, when the role falls while it is open', () => {
  let router: Router;
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    localStorage.clear();
    localStorage.setItem('rd_token', 'token');
    localStorage.setItem('rd_token_exp', String(Date.now() + 600_000));
    localStorage.setItem('rd_role', 'admin');
    await TestBed.configureTestingModule({
      imports: [SettingsComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        provideRouter(routes.map(route => aroundSettings(route))),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    }).compileComponents();
    router  = TestBed.inject(Router);
    harness = await RouterTestingHarness.create();
  });

  afterEach(() => vi.restoreAllMocks());

  /** The next token says the user is this now: what a page hears after a request was answered 401. */
  async function becomes(role: UserRole, permissions: number = ALL_VIEW_PERMISSIONS): Promise<void> {
    TestBed.inject(AuthService).refresh().subscribe();
    TestBed.inject(HttpTestingController).expectOne('/api/auth/refresh').flush({ token: 'next', expiresIn: 900, role, permissions });
    await harness.fixture.whenStable();
  }

  it.each([
    [ALL_VIEW_PERMISSIONS,   '/events'],
    [ViewPermission.Metrics, '/metrics'],
    [0,                      '/signals'],
  ])('a viewer with the scopes %i is led to %s, and Back does not return to an empty page', async (scopes, page) => {
    await harness.navigateByUrl('/settings?tab=users');
    const navigate = vi.spyOn(router, 'navigateByUrl');
    await becomes('viewer', scopes);
    expect(router.url).toBe(page);
    expect(navigate).toHaveBeenCalledExactlyOnceWith(page, { replaceUrl: true });
  });

  it('the way back from a user\'s page leads a viewer on as well', async () => {
    await harness.navigateByUrl('/settings/users/7');
    await becomes('viewer');
    await router.navigate(['/settings'], { queryParams: { tab: 'users' } });   // the page's own Back
    await harness.fixture.whenStable();
    expect(router.url).toBe('/events');
  });

  it('a manager stays, and what was typed into a section that went is not waited for', async () => {
    const settings = await harness.navigateByUrl('/settings?tab=users', SettingsComponent);
    const users = harness.fixture.debugElement.query(By.directive(UsersSectionComponent)).componentInstance as UsersSectionComponent;
    users.newUsername.set('someone');
    await harness.fixture.whenStable();
    expect(settings.dirtyTabsList()).toEqual(['users']);

    await becomes('manager');

    expect(router.url).toBe('/settings?tab=users');
    expect(harness.fixture.debugElement.query(By.directive(UsersSectionComponent))).toBeNull();
    expect(settings.dirtyTabsList()).toEqual([]);
    const leaving = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(leaving);
    expect(leaving.defaultPrevented).toBe(false);
  });

  it('a viewer is led on without being asked about a form that is gone', async () => {
    const asked = vi.spyOn(window, 'confirm').mockReturnValue(false);
    await harness.navigateByUrl('/settings?tab=users');
    const users = harness.fixture.debugElement.query(By.directive(UsersSectionComponent)).componentInstance as UsersSectionComponent;
    users.newUsername.set('someone');
    await harness.fixture.whenStable();

    await becomes('viewer');

    expect(asked).not.toHaveBeenCalled();
    expect(router.url).toBe('/events');
  });

  it('signed out, the page leads nowhere by itself: the sign-out goes to the login page', async () => {
    await harness.navigateByUrl('/settings');
    const navigate = vi.spyOn(router, 'navigateByUrl');
    TestBed.inject(AuthService).logout();
    harness.detectChanges();   // the page is still here while the code of the login page is fetched
    await harness.fixture.whenStable();
    expect(navigate.mock.calls.map(([to]) => router.serializeUrl(to as never))).toEqual(['/login']);
    expect(router.url).toBe('/login');
  });
});
