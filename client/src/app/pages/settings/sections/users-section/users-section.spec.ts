import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { beforeEach, describe, expect, it } from 'vitest';

import { ROLE_HINTS, UserRole } from '../../../../core/models/auth.model';
import { SettingsDirtyService } from '../../settings-dirty.service';
import { UsersSectionComponent } from './users-section';

describe('Settings → Users: what the chosen role can do', () => {
  let fixture: ComponentFixture<UsersSectionComponent>;
  const page = () => fixture.nativeElement as HTMLElement;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]), SettingsDirtyService,
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    fixture = TestBed.createComponent(UsersSectionComponent);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/users').flush([]);
    http.expectOne('/api/users/oauth-domains').flush([]);
    await fixture.whenStable();
  });

  async function openTab(text: string): Promise<void> {
    [...page().querySelectorAll<HTMLButtonElement>('.add-tab')].find(b => b.textContent!.trim() === text)!.click();
    await fixture.whenStable();
  }

  /** The line the role's select points at, so that a screen reader says the two together. */
  function hintOf(select: HTMLSelectElement): string {
    const id = select.getAttribute('aria-describedby')!;
    const lines = page().querySelectorAll('#' + id);
    expect(lines.length).toBe(1);
    return lines[0].textContent!.trim();
  }

  it.each([['Local user', 'role'], ['OAuth email', 'orole'], ['OAuth domain', 'drole']])(
    'under the form of %s the line follows the role', async (tab, name) => {
      await openTab(tab);
      const select = page().querySelector<HTMLSelectElement>(`select[name="${name}"]`)!;
      expect(hintOf(select)).toBe(ROLE_HINTS.viewer);

      for (const role of ['manager', 'admin', 'viewer'] as UserRole[]) {
        select.value = role;
        select.dispatchEvent(new Event('change'));
        await fixture.whenStable();
        expect(hintOf(select)).toBe(ROLE_HINTS[role]);
      }
    });

  it('every choice has a name for a screen reader', async () => {
    const names: (string | null)[][] = [];
    for (const tab of ['Local user', 'OAuth email', 'OAuth domain']) {
      await openTab(tab);
      names.push([...page().querySelectorAll('select')].map(s => s.getAttribute('aria-label')));
    }
    expect(names).toEqual([['Role'], ['Provider', 'Role'], ['Provider', 'Default role']]);
  });

  it('each form has a role, and a line, of its own', async () => {
    fixture.componentInstance.newRole.set('admin');
    await fixture.whenStable();
    await openTab('OAuth email');
    expect(hintOf(page().querySelector<HTMLSelectElement>('select[name="orole"]')!)).toBe(ROLE_HINTS.viewer);
  });
});
