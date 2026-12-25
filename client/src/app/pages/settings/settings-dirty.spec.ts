import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, beforeEach } from 'vitest';

import { SettingsDirtyService } from './settings-dirty.service';
import { EventsSectionComponent } from './sections/events-section/events-section';
import { RetentionSectionComponent } from './sections/retention-section/retention-section';
import { UsersSectionComponent } from './sections/users-section/users-section';
import { ApiKeysSectionComponent } from './sections/api-keys-section/api-keys-section';
import { AuthService } from '../../core/services/auth.service';

/** What `GET /api/storage-limit` answers on a server whose limit is on. */
const STORAGE_LIMIT = {
  enabled: true, maxLogBytes: 200 * 1024 ** 3, minFreeBytes: 20 * 1024 ** 3, logBytes: 1024 ** 3,
  disk: { path: '/data', totalBytes: 512 * 1024 ** 3, freeBytes: 500 * 1024 ** 3, logsBytes: 1024 ** 3,
          tracesBytes: 0, metricsBytes: 0, databaseBytes: 0, otherBytes: 11 * 1024 ** 3 },
  lastRemoval: null, shortened: [], unkept: null,
};
/** What `GET /api/retention/services` answers with one service listed. */
const TERMS = {
  unreadable: false,
  services: [{ service: 'gateway', verboseDays: null, debugDays: 1, informationDays: 7, warningDays: null,
               errorDays: null, fatalDays: null, storedEvents: 1200, oldestEvent: null }],
};
const POLICY = {
  verboseDays: 3, debugDays: 5, informationDays: 14, warningDays: 30,
  errorDays: 60, fatalDays: 90, metricsDays: 30, tracesDays: 7,
};

/**
 * A settings page nobody has typed into must not claim unsaved changes.
 *
 * The symptom this pins: leaving Settings always raised the canDeactivate confirm, even on a
 * visit where nothing was touched. The guard reads one aggregated flag, so any single section
 * reporting dirty on mount is enough to produce it — which makes "which section" the whole
 * question, and the reason each one gets its own case here rather than one test over the
 * container.
 */
describe('Settings — a section that was never touched is not dirty', () => {
  let dirty: SettingsDirtyService;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        SettingsDirtyService,
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    dirty = TestBed.inject(SettingsDirtyService);
  });

  it('events section: mounting reports nothing dirty', async () => {
    const f = TestBed.createComponent(EventsSectionComponent);
    await f.whenStable();
    expect(dirty.dirtyTabsList()).toEqual([]);
  });

  it('retention section: mounting, then the GET landing, reports nothing dirty', async () => {
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();

    // The load is what makes this interesting: `saved` and the eight field signals are set
    // from the same response, so any difference between them afterwards is the component's
    // own doing rather than the user's.
    const http = TestBed.inject(HttpTestingController);
    const req = http.expectOne('/api/retention');
    req.flush(POLICY);
    // The card of terms by service loads its table and the names it offers: loaded, not edited.
    http.expectOne('/api/retention/services').flush(TERMS);
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    // The tab's second card loads its own limit, and shows it as loaded: not an edit either.
    http.expectOne('/api/storage-limit').flush(STORAGE_LIMIT);
    await f.whenStable();

    expect(dirty.dirtyTabsList()).toEqual([]);
    http.verify();
  });

  it('retention section: an edit in either card is the tab\'s, and one card being clean does not clear the other\'s', async () => {
    // An administrator: the limit card lets nobody else change it. The service reads the role as it is made.
    localStorage.setItem('rd_role', 'admin');
    expect(TestBed.inject(AuthService).isAdmin()).toBe(true);
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/retention').flush(POLICY);
    http.expectOne('/api/retention/services').flush(TERMS);
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    http.expectOne('/api/storage-limit').flush(STORAGE_LIMIT);
    await f.whenStable();
    const el = f.nativeElement as HTMLElement;
    const limitSwitch = el.querySelector<HTMLButtonElement>('app-storage-limit-card .sl-sw')!;
    const days = el.querySelector<HTMLInputElement>('.retention-grid .days-input')!;
    const setDays = async (value: string) => {
      days.value = value;
      days.dispatchEvent(new Event('input'));
      await f.whenStable();
    };

    // The limit card alone.
    limitSwitch.click();
    await f.whenStable();
    expect(dirty.dirtyTabsList()).toEqual(['retention']);

    // Both; then the policy card goes back to what is saved, and the limit card's edit still stands.
    await setDays('4');
    expect(dirty.dirtyTabsList()).toEqual(['retention']);
    await setDays('3');
    expect(dirty.dirtyTabsList()).toEqual(['retention']);

    // The limit card goes back too.
    limitSwitch.click();
    await f.whenStable();
    expect(dirty.dirtyTabsList()).toEqual([]);

    // And the policy card alone.
    await setDays('4');
    expect(dirty.dirtyTabsList()).toEqual(['retention']);
    // What the policy card shows is what an empty cell below it uses, edit and all.
    const cell = el.querySelector<HTMLInputElement>('app-service-terms-card input.days')!;
    expect(cell.placeholder).toBe('4');
    await setDays('3');
    expect(dirty.dirtyTabsList()).toEqual([]);

    // The card of terms by service alone: an edit there is the tab's too.
    cell.value = '2';
    cell.dispatchEvent(new Event('input'));
    await f.whenStable();
    expect(dirty.dirtyTabsList()).toEqual(['retention']);
    cell.value = '';
    cell.dispatchEvent(new Event('input'));
    await f.whenStable();
    expect(dirty.dirtyTabsList()).toEqual([]);
  });

  it('retention section: an empty cell of a service shows no term until the policy is loaded, then the policy\'s', async () => {
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const policy = http.expectOne('/api/retention');
    // The table of services lands first: the form above still holds the values it was made with, which are nobody’s policy.
    http.expectOne('/api/retention/services').flush(TERMS);
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    http.expectOne('/api/storage-limit').flush(STORAGE_LIMIT);
    await f.whenStable();
    const cells = () => [...(f.nativeElement as HTMLElement).querySelectorAll<HTMLInputElement>('app-service-terms-card input.days')];
    expect(cells().map(c => c.placeholder)).toEqual(['', '', '', '', '', '']);

    policy.flush(POLICY);
    await f.whenStable();

    expect(cells().map(c => c.placeholder)).toEqual(['3', '5', '14', '30', '60', '90']);
    http.verify();
  });

  it('retention section: the eight windows are two columns of four, levels first', async () => {
    const f = TestBed.createComponent(RetentionSectionComponent);
    await f.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/retention').flush(POLICY);
    http.expectOne('/api/retention/services').flush(TERMS);
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    http.expectOne('/api/storage-limit').flush(STORAGE_LIMIT);
    await f.whenStable();
    const el = f.nativeElement as HTMLElement;

    const rows = [...el.querySelectorAll('.retention-grid .level-row')];
    expect(rows.map(r => r.querySelector('.level-label')!.textContent!.trim()))
      .toEqual(['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal', 'Metrics', 'Traces']);
    expect(rows.map(r => r.querySelector<HTMLInputElement>('.days-input')!.value))
      .toEqual(['3', '5', '14', '30', '60', '90', '30', '7']);
    expect(rows.every(r => r.querySelector('.dot') !== null)).toBe(true);
    // The tab's cards, in the order of the page.
    expect([...el.querySelectorAll('.section__title')].map(t => t.textContent!.trim()))
      .toEqual(['Retention policy', 'Terms by service', 'Storage limit']);
    // An empty cell of a service's row shows the term the card above has for its level.
    expect([...el.querySelectorAll<HTMLInputElement>('app-service-terms-card input.days')].map(c => c.placeholder))
      .toEqual(['3', '5', '14', '30', '60', '90']);
  });

  it('users section: mounting, with both loads landing, reports nothing dirty', async () => {
    const f = TestBed.createComponent(UsersSectionComponent);
    await f.whenStable();

    const http = TestBed.inject(HttpTestingController);
    // Both list loads answer with content, because "dirty" here is about the CREATE forms and
    // an empty install cannot show a form being prefilled from a response.
    for (const req of http.match(() => true)) {
      req.flush(req.request.url.includes('domain')
        ? [{ id: 'd1', provider: 'google', domain: 'example.com', role: 'viewer', permissions: 15 }]
        : [{ id: 'u1', username: 'admin', role: 'admin', provider: 'local', permissions: 15 }]);
    }
    await f.whenStable();

    expect(dirty.dirtyTabsList()).toEqual([]);
  });

  it('api-keys section: mounting, with the load landing, reports nothing dirty', async () => {
    const f = TestBed.createComponent(ApiKeysSectionComponent);
    await f.whenStable();

    const http = TestBed.inject(HttpTestingController);
    for (const req of http.match(() => true)) {
      req.flush([{ id: 'k1', name: 'agent', description: '', permissions: 15, createdAt: '2026-01-01T00:00:00Z' }]);
    }
    await f.whenStable();

    expect(dirty.dirtyTabsList()).toEqual([]);
  });
});
