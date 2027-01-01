import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { BehaviorSubject } from 'rxjs';
import { beforeEach, describe, expect, it } from 'vitest';

import { AuthService } from '../../core/services/auth.service';
import { UserRole } from '../../core/models/auth.model';
import { SettingsComponent } from './settings';
import { SettingsTabId } from './settings-tab';

const TABS: Record<'manager' | 'admin', string[]> = {
  manager: ['Dashboards', 'Events', 'API Keys'],
  admin:   ['Dashboards', 'Events', 'Retention', 'Users', 'API Keys', 'AI / MCP', 'Updates'],
};
const SECTIONS: Record<'manager' | 'admin', string[]> = {
  manager: ['app-dashboards-section', 'app-events-section', 'app-api-keys-section'],
  // AI / MCP is loaded the first time its tab is opened.
  admin:   ['app-dashboards-section', 'app-events-section', 'app-retention-section', 'app-users-section',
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
