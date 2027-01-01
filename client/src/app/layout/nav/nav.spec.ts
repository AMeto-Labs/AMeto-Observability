import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { beforeEach, describe, expect, it } from 'vitest';

import { NavComponent } from './nav';
import { ALL_VIEW_PERMISSIONS, UserRole } from '../../core/models/auth.model';

describe('the navigation, by role', () => {
  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
  });

  async function shown(role: UserRole, permissions = ALL_VIEW_PERMISSIONS as number): Promise<ComponentFixture<NavComponent>> {
    localStorage.setItem('rd_role', role);
    localStorage.setItem('rd_perms', String(permissions));
    const f = TestBed.createComponent(NavComponent);
    await f.whenStable();
    return f;
  }

  const labels = (f: ComponentFixture<NavComponent>, of: string) =>
    [...(f.nativeElement as HTMLElement).querySelectorAll(of)].map(a => a.textContent!.trim());

  /** The phone's sheet: what the bar has no room for. */
  async function sheet(f: ComponentFixture<NavComponent>): Promise<string[]> {
    (f.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.nav-item--more')!.click();
    await f.whenStable();
    return labels(f, 'a.nav-sheet-item');
  }

  it('a viewer has no Settings, in the rail or in the phone\'s More sheet', async () => {
    const f = await shown('viewer');
    expect(labels(f, 'a.nav-item')).toEqual(['Logs', 'Query', 'Stats', 'Traces', 'Metrics', 'Alerts', 'Reference']);
    expect(await sheet(f)).toEqual(['Query', 'Stats', 'Reference']);
  });

  it.each(['manager', 'admin'] as const)('a %s has Settings in both, and Nodes on the phone', async role => {
    const f = await shown(role);
    expect(labels(f, 'a.nav-item')).toEqual(['Logs', 'Query', 'Stats', 'Traces', 'Metrics', 'Alerts', 'Reference', 'Settings']);
    expect(await sheet(f)).toEqual(['Query', 'Stats', 'Nodes', 'Settings', 'Reference']);
  });

  it('the scopes take pages away from a manager, and not Settings', async () => {
    const f = await shown('manager', 0);
    expect(labels(f, 'a.nav-item')).toEqual(['Alerts', 'Reference', 'Settings']);
    expect(await sheet(f)).toEqual(['Nodes', 'Settings', 'Reference']);
  });
});
