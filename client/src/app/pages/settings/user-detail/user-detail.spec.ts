import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { beforeEach, describe, expect, it } from 'vitest';

import { ROLE_HINTS, UserDetailDto, UserRole } from '../../../core/models/auth.model';
import { UserDetailComponent } from './user-detail';

const USER: UserDetailDto = {
  id: 'u1', username: 'ops@example.com', displayName: 'On duty', email: 'ops@example.com', provider: 'google',
  role: 'manager', permissions: 9, createdAt: '2026-12-01T00:00:00Z', blocked: false, sessions: [],
};

describe('A user\'s page: what the chosen role can do', () => {
  let fixture: ComponentFixture<UserDetailComponent>;
  const page = () => fixture.nativeElement as HTMLElement;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'u1' }) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    fixture = TestBed.createComponent(UserDetailComponent);
    await fixture.whenStable();
    TestBed.inject(HttpTestingController).expectOne('/api/users/u1').flush(USER);
    await fixture.whenStable();
  });

  it('is there while the user is edited, and follows the role', async () => {
    expect(page().querySelector('#role-hint')).toBeNull();

    fixture.componentInstance.startEdit();
    await fixture.whenStable();
    const select = page().querySelector<HTMLSelectElement>('select[aria-describedby="role-hint"]')!;
    const hint = () => page().querySelector('#role-hint')!.textContent!.trim();
    expect(hint()).toBe(ROLE_HINTS.manager);

    for (const role of ['admin', 'viewer'] as UserRole[]) {
      select.value = role;
      select.dispatchEvent(new Event('change'));
      await fixture.whenStable();
      expect(hint()).toBe(ROLE_HINTS[role]);
    }
  });
});
