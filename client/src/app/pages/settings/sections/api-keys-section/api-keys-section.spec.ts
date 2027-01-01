import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { beforeEach, describe, expect, it } from 'vitest';

import { ALL_VIEW_PERMISSIONS, ApiKeyDto, ApiKeyPermission, UserRole, ViewPermission, keyRightsWithin } from '../../../../core/models/auth.model';
import { AuthService } from '../../../../core/services/auth.service';
import { SettingsDirtyService } from '../../settings-dirty.service';
import { ApiKeysSectionComponent } from './api-keys-section';

const LOGS = ViewPermission.Logs | ViewPermission.Stats;
const EVERY_RIGHT = 63;

const key = (id: string, permissions: number): ApiKeyDto =>
  ({ id, name: id, description: '', permissions, keyPreview: 'abc…', createdBy: 'admin', createdAt: '2026-12-01T00:00:00Z' });

describe('what a user may give an API key', () => {
  // The same rule as the server's ApiKeyScopes.Needs, right by right.
  it.each([
    [0, 0],
    [ViewPermission.Stats, 0],
    [ViewPermission.Logs, ApiKeyPermission.Logs],
    [LOGS, ApiKeyPermission.Logs | ApiKeyPermission.ReadLogs],
    [ViewPermission.Traces, ApiKeyPermission.Traces | ApiKeyPermission.ReadTraces],
    [ViewPermission.Metrics, ApiKeyPermission.Metrics | ApiKeyPermission.ReadMetrics],
    [ALL_VIEW_PERMISSIONS, EVERY_RIGHT],
  ])('the scopes %i: the rights %i', (scopes, rights) => {
    expect(keyRightsWithin(scopes)).toBe(rights);
  });
});

describe('the API keys, for a manager and for an administrator', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SettingsDirtyService,
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  async function shown(role: UserRole, scopes: number, keys: ApiKeyDto[] = []): Promise<ComponentFixture<ApiKeysSectionComponent>> {
    localStorage.setItem('rd_role', role);
    localStorage.setItem('rd_perms', String(scopes));
    const f = TestBed.createComponent(ApiKeysSectionComponent);
    await f.whenStable();
    http.expectOne('/api/auth/keys').flush(keys);
    await f.whenStable();
    return f;
  }

  const page = (f: ComponentFixture<ApiKeysSectionComponent>) => f.nativeElement as HTMLElement;
  const button = (f: ComponentFixture<ApiKeysSectionComponent>, text: string) =>
    [...page(f).querySelectorAll<HTMLButtonElement>('button')].find(b => b.textContent!.trim() === text)!;

  async function press(f: ComponentFixture<ApiKeysSectionComponent>, b: HTMLButtonElement): Promise<void> {
    b.click();
    await f.whenStable();
  }

  /** The grid as it stands: signal by signal, writing then reading. `-` is a right that is not theirs to give. */
  const grid = (f: ComponentFixture<ApiKeysSectionComponent>) =>
    [...page(f).querySelectorAll<HTMLInputElement>('.perm-grid input')].map(i => (i.disabled ? '-' : i.checked ? 'x' : '.')).join('');

  async function name(f: ComponentFixture<ApiKeysSectionComponent>, value: string): Promise<void> {
    const input = page(f).querySelector<HTMLInputElement>('input[placeholder="Production ingest"]')!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await f.whenStable();
  }

  it('a manager ticks the rights within their scopes, and a new key starts with the writing of those', async () => {
    const f = await shown('manager', LOGS);
    await press(f, button(f, 'Create API key'));
    expect(grid(f)).toBe('x.----');
    expect(page(f).textContent).toContain('You can give a key only what you may see yourself.');

    await name(f, 'billing');
    await press(f, button(f, 'Create'));
    const made = http.expectOne('/api/auth/keys');
    expect(made.request.body).toMatchObject({ name: 'billing', permissions: ApiKeyPermission.Logs });
  });

  it('logs without Stats can be written and not read', async () => {
    const f = await shown('manager', ViewPermission.Logs | ViewPermission.Traces);
    await press(f, button(f, 'Create API key'));
    expect(grid(f)).toBe('x-x.--');
  });

  it.each([['manager', ALL_VIEW_PERMISSIONS], ['admin', 0]] as const)(
    'a %s who sees everything gives every right', async (role, scopes) => {
      const f = await shown(role, scopes, [key('wide', EVERY_RIGHT)]);
      expect([...page(f).querySelectorAll<HTMLButtonElement>('.action-cell button')].map(b => b.disabled)).toEqual([false, false]);
      await press(f, button(f, 'Create API key'));
      expect(grid(f)).toBe('x.x.x.');
      expect(page(f).textContent).not.toContain('You can give a key only');
    });

  it('a manager who sees no signal a key covers creates none, and is told why', async () => {
    const f = await shown('manager', ViewPermission.Stats);
    expect(button(f, 'Create API key').disabled).toBe(true);
    expect(page(f).textContent).toContain('you see no logs, traces or metrics');
  });

  it('a key that covers more is listed, and is not the manager\'s to change or delete', async () => {
    const f = await shown('manager', LOGS, [
      key('within', ApiKeyPermission.Logs | ApiKeyPermission.ReadLogs),
      key('wider', ApiKeyPermission.Logs | ApiKeyPermission.ReadTraces),
    ]);
    const cells = [...page(f).querySelectorAll<HTMLElement>('.action-cell')];
    expect(cells.map(c => [...c.querySelectorAll('button')].map(b => b.disabled))).toEqual([[false, false], [true, true]]);
    expect(cells.map(c => c.title)).toEqual(['', 'This key covers what you may not see yourself. Only an administrator can change or delete it.']);
  });

  // A tooltip is for a mouse: on a phone and with a keyboard the line is all there is.
  it('why a key is not theirs is a line under the table, there only with such a key', async () => {
    const line = 'A key whose buttons are dimmed covers what you may not see yourself.';
    const within = key('within', ApiKeyPermission.Logs), wider = key('wider', ApiKeyPermission.ReadTraces);

    const f = await shown('manager', LOGS, [within, wider]);
    expect(page(f).textContent).toContain(line);
    await press(f, page(f).querySelector<HTMLButtonElement>('button[aria-label="Revoke key"]')!);
    http.expectOne(r => r.method === 'DELETE').flush(null);
    await f.whenStable();
    expect(page(f).textContent).toContain(line);

    expect(page(await shown('manager', LOGS, [within])).textContent).not.toContain(line);
  });

  it('scopes narrowed while the form is open: what is ticked and no longer theirs is neither shown as given nor sent', async () => {
    const f = await shown('manager', ALL_VIEW_PERMISSIONS);
    await press(f, button(f, 'Create API key'));
    await name(f, 'billing');
    expect(grid(f)).toBe('x.x.x.');

    TestBed.inject(AuthService).refresh().subscribe();
    http.expectOne('/api/auth/refresh').flush({ token: 'a.b.c', expiresIn: 900, role: 'manager', permissions: LOGS });
    await f.whenStable();
    expect(grid(f)).toBe('x.----');
    expect([...page(f).querySelectorAll<HTMLInputElement>('.perm-grid input')].map(i => i.checked))
      .toEqual([true, false, false, false, false, false]);

    await press(f, button(f, 'Create'));
    expect(http.expectOne(r => r.method === 'POST').request.body).toMatchObject({ permissions: ApiKeyPermission.Logs });
  });

  it('a value that is taken: the server\'s sentence, and the form as it was filled in', async () => {
    const f = await shown('admin', 0);
    await press(f, button(f, 'Create API key'));
    await name(f, 'billing');
    const value = page(f).querySelector<HTMLInputElement>('input[placeholder="Leave empty to auto-generate"]')!;
    value.value = 'my-own-key';
    value.dispatchEvent(new Event('input'));
    await press(f, button(f, 'Create'));

    const made = http.expectOne(r => r.method === 'POST');
    expect(made.request.body).toMatchObject({ name: 'billing', key: 'my-own-key' });
    made.flush({ error: 'This key value is already in use.' }, { status: 409, statusText: 'Conflict' });
    await f.whenStable();
    expect(page(f).querySelector('.form-error')!.textContent).toBe('This key value is already in use.');
    expect(value.isConnected && value.value).toBe('my-own-key');
    expect(button(f, 'Create').disabled).toBe(false);
  });

  // The scopes may have been narrowed a moment ago: then the server knows it first, and says it.
  it('the server\'s refusal is shown in its own words: of a new key, of a change and of a deletion', async () => {
    const refusal = { status: 403, statusText: 'Forbidden' };
    const f = await shown('manager', ALL_VIEW_PERMISSIONS, [key('k1', ApiKeyPermission.Logs)]);

    await press(f, button(f, 'Create API key'));
    await name(f, 'billing');
    await press(f, button(f, 'Create'));
    http.expectOne(r => r.method === 'POST').flush({ error: 'This one also needs: Traces.' }, refusal);
    await f.whenStable();
    expect(page(f).querySelector('.form-error')!.textContent).toBe('This one also needs: Traces.');
    await press(f, button(f, 'Cancel'));

    await press(f, page(f).querySelector<HTMLButtonElement>('button[aria-label="Edit permissions"]')!);
    await press(f, button(f, 'Save'));
    http.expectOne(r => r.method === 'PATCH').flush({ error: 'Your role does not manage API keys.' }, refusal);
    await f.whenStable();
    expect(page(f).querySelector('.form-error')!.textContent).toBe('Your role does not manage API keys.');
    await press(f, button(f, 'Cancel'));

    await press(f, page(f).querySelector<HTMLButtonElement>('button[aria-label="Revoke key"]')!);
    http.expectOne(r => r.method === 'DELETE').flush({ error: 'Only an administrator can change or delete it.' }, refusal);
    await f.whenStable();
    expect(page(f).querySelector('.form-error')!.textContent).toBe('Only an administrator can change or delete it.');
    expect(page(f).querySelectorAll('tbody .action-cell').length).toBe(1);
  });
});
