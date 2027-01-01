import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';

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

describe('A user\'s page: one\'s own', () => {
  const page = (f: ComponentFixture<UserDetailComponent>) => f.nativeElement as HTMLElement;
  const button = (f: ComponentFixture<UserDetailComponent>, text: string) =>
    [...page(f).querySelectorAll('button')].find(b => b.textContent!.trim() === text)!;

  /** The page of USER, signed in as `me`; null is a token that does not say who. */
  async function shown(me: string | null): Promise<ComponentFixture<UserDetailComponent>> {
    localStorage.clear();
    localStorage.setItem('rd_role', 'admin');
    localStorage.setItem('rd_token', `h.${btoa(JSON.stringify(me === null ? {} : { unique_name: me }))}.s`);
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'u1' }) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const f = TestBed.createComponent(UserDetailComponent);
    await f.whenStable();
    TestBed.inject(HttpTestingController).expectOne('/api/users/u1').flush(USER);
    await f.whenStable();
    return f;
  }

  afterEach(() => localStorage.clear());

  // The server compares the names in any case.
  it.each(['ops@example.com', 'Ops@Example.com'])('%s may not block or delete themselves, and reads why', async me => {
    const f = await shown(me);
    expect(button(f, 'Block user').disabled).toBe(true);
    expect(button(f, 'Delete user').disabled).toBe(true);
    expect(page(f).textContent).toContain('This is your own account: you cannot block it.');
    expect(page(f).textContent).toContain('This is your own account: you cannot delete it. Another administrator can.');
    // What the server lets one do to oneself stays open.
    expect(button(f, 'Edit').disabled).toBe(false);
  });

  it.each(['admin', null])('on another\'s page (signed in as %s) both are open, and say what they do', async me => {
    const f = await shown(me);
    expect(button(f, 'Block user').disabled).toBe(false);
    expect(button(f, 'Delete user').disabled).toBe(false);
    expect(page(f).textContent).not.toContain('This is your own account');
    expect(page(f).textContent).toContain('Permanently delete this user.');
  });
});
