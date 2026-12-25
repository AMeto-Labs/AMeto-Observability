import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

import { AuthService } from '../../../../../core/services/auth.service';
import { StorageLimitPlan, StorageLimitStatus } from '../../../../../core/models/storage-limit.model';
import {
  STORAGE_LIMIT_CONFIRM_SETTLE_MS, STORAGE_LIMIT_REFRESH_MS, StorageLimitCardComponent, fmtBeside, fmtDiskSize, fmtRoundSize,
} from './storage-limit-card';

const GB = 1024 ** 3;
const MB = 1024 ** 2;

/** A moment of this year in the browser's own zone, so the card writes it without a year. */
const at = (month: number, day: number, hour: number): string =>
  new Date(new Date().getFullYear(), month - 1, day, hour, 0).toISOString();

/** A moment of this year to the minute, in the browser's own zone. */
const atMinute = (month: number, day: number, hour: number, minute: number): string =>
  new Date(new Date().getFullYear(), month - 1, day, hour, minute).toISOString();

/** What the server answers of a limit that removes nothing the limit in force keeps. */
const nothingMore: StorageLimitPlan = { files: 0, bytes: 0, newestAt: null, savedFiles: 0, unkept: null };

/** The board's window: 82 files, 42.6 GB, with events up to 11 Oct 08:40. */
function plan(over: Partial<StorageLimitPlan> = {}): StorageLimitPlan {
  return { files: 82, bytes: 42.6 * GB, newestAt: atMinute(10, 11, 8, 40), savedFiles: 0, unkept: null, ...over };
}

/** The disk of the approved board: 512 GB, logs 142.3 GB of a 200 GB limit. */
function status(over: Partial<StorageLimitStatus> = {}): StorageLimitStatus {
  return {
    enabled: true,
    maxLogBytes: 200 * GB,
    minFreeBytes: 20 * GB,
    logBytes: 142.3 * GB,
    disk: {
      path: '/data',
      totalBytes: 512 * GB,
      freeBytes: 315.6 * GB,
      logsBytes: 142.3 * GB,
      tracesBytes: 38 * GB,
      metricsBytes: 12.4 * GB,
      databaseBytes: 0.6 * GB,
      otherBytes: 3.1 * GB,
    },
    lastRemoval: null,
    shortened: [],
    unkept: null,
    ...over,
  };
}

describe('Settings → Retention: the storage limit card', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<StorageLimitCardComponent>;
  const admin = signal(true);

  const el = () => fixture.nativeElement as HTMLElement;
  const text = (selector: string) => (el().querySelector(selector)?.textContent ?? '').replace(/[ \n]+/g, ' ').trim();
  const width = (selector: string) => (el().querySelector<HTMLElement>(selector)?.style.width ?? '');
  const input = (id: string) => el().querySelector<HTMLInputElement>('#' + id)!;

  /** The card's clock for the window's first moment, moved by hand. */
  let clock = 0;

  async function mount(answer: StorageLimitStatus | 'fails' = status()): Promise<void> {
    fixture = TestBed.createComponent(StorageLimitCardComponent);
    clock = 7_000;
    fixture.componentInstance.clock = () => clock;
    await fixture.whenStable();
    const req = http.expectOne('/api/storage-limit');
    expect(req.request.method).toBe('GET');
    if (answer === 'fails') req.flush('no', { status: 500, statusText: 'Server Error' });
    else req.flush(answer);
    await fixture.whenStable();
  }

  async function type(id: string, value: string): Promise<void> {
    const field = input(id);
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  }

  async function click(selector: string): Promise<void> {
    el().querySelector<HTMLElement>(selector)!.click();
    await fixture.whenStable();
  }

  /**
   * Answers what Save asks of a limit that is on — what it would remove — and gives the request
   * back. A window the answer brings up has been up for its first moment (`settled`) unless told not.
   */
  async function answerPlan(answer: StorageLimitPlan = nothingMore, settled = true) {
    const asked = http.expectOne('/api/storage-limit/plan');
    expect(asked.request.method).toBe('POST');
    asked.flush(answer);
    await fixture.whenStable();
    if (settled) clock += STORAGE_LIMIT_CONFIRM_SETTLE_MS;
    return asked;
  }

  const SAVE = '.card-footer .btn';
  const dialog = () => el().querySelector<HTMLElement>('[role="dialog"]');
  const dialogButtons = () => [...el().querySelectorAll<HTMLButtonElement>('.confirm-actions .btn')];

  beforeEach(() => {
    admin.set(true);
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: { isAdmin: admin } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  // ── What it shows ─────────────────────────────────────────────────────────

  it('shows the saved limit, the logs against it and the disk in parts', async () => {
    await mount();

    expect(el().querySelector('.sl-sw')!.getAttribute('aria-checked')).toBe('true');
    expect(el().querySelector('.sl-sw')!.getAttribute('aria-label')).toBe('Limit the disk space of logs');
    expect(text('.sw-label')).toBe('Limit the disk space of logs');
    expect(input('sl-max').value).toBe('200');
    expect(input('sl-free').value).toBe('20');

    const meters = el().querySelectorAll('.meter');
    expect(meters.length).toBe(2);
    expect(text('.meter-head')).toBe('Logs142.3 GB of 200 GB');
    expect(parseFloat(width('.track .fill'))).toBeCloseTo(71.15, 2);
    expect(el().querySelector('.track .over')).toBeNull();
    expect(el().querySelector<HTMLElement>('.track .mark')!.style.left).toBe('100%');
    expect(el().querySelector('.track')!.getAttribute('aria-label')).toBe('Logs: 142.3 GB of 200 GB');

    expect((meters[1].querySelector('.meter-head')!.textContent ?? '').trim()).toBe('Disk /data — 512 GB');
    const legend = [...el().querySelectorAll('.legend span')].map(s => (s.textContent ?? '').trim());
    expect(legend).toEqual(['Logs 142.3 GB', 'Traces 38.0 GB', 'Metrics 12.4 GB', 'Database 0.6 GB', 'Other 3.1 GB', 'Free 315.6 GB']);
    const parts = [...el().querySelectorAll<HTMLElement>('.track.stacked i')];
    expect(parts.map(p => p.className)).toEqual(['p-logs', 'p-traces', 'p-metrics', 'p-db', 'p-other', 'p-free']);
    expect(parseFloat(parts[0].style.width)).toBeCloseTo(27.79, 2);
    expect(parts.reduce((sum, p) => sum + parseFloat(p.style.width), 0)).toBeCloseTo(100, 6);

    expect(text('.hint')).toBe('Last removal for the limit: never');
    expect(el().querySelector('.banner')).toBeNull();
    expect(text('.card-footer .btn')).toBe('Save');
  });

  it('draws no meter of logs while the limit is off, and still the disk', async () => {
    await mount(status({ enabled: false, maxLogBytes: 0, minFreeBytes: 0 }));

    expect(el().querySelector('.sl-sw')!.getAttribute('aria-checked')).toBe('false');
    expect(input('sl-max').value).toBe('');
    expect(input('sl-free').value).toBe('');
    expect(el().querySelectorAll('.meter').length).toBe(1);
    expect(text('.meter-head')).toBe('Disk /data — 512 GB');
  });

  it('draws no meter of logs for a limit that is off and still has its size', async () => {
    await mount(status({ enabled: false }));

    expect(input('sl-max').value).toBe('200');
    expect(el().querySelectorAll('.meter').length).toBe(1);
    expect(text('.meter-head')).toBe('Disk /data — 512 GB');

    // Switched on in the form, it is drawn against that size before any save.
    await click('.sl-sw');
    expect(text('.meter-head')).toBe('Logs142.3 GB of 200 GB');
  });

  it('follows the size as it is typed: the meter is against the limit in the form', async () => {
    await mount();

    await type('sl-max', '284.6');

    expect(text('.meter-head')).toBe('Logs142.3 GB of 284.6 GB');
    expect(parseFloat(width('.track .fill'))).toBeCloseTo(50, 6);
  });

  it('past the limit, the bar is the logs and the mark is where the limit lies in them', async () => {
    await mount(status({ logBytes: 231 * GB }));

    expect(text('.meter-head')).toBe('Logs231.0 GB of 200 GB');
    expect(parseFloat(width('.track .fill'))).toBeCloseTo(86.58, 2);
    expect(parseFloat(width('.track .over'))).toBeCloseTo(13.42, 2);
    expect(parseFloat(el().querySelector<HTMLElement>('.track .mark')!.style.left)).toBeCloseTo(86.58, 2);
    expect(el().querySelector('.track .fill')!.classList.contains('whole')).toBe(false);
  });

  it('names the disk without a path the server did not send, and draws none it cannot size', async () => {
    const s = status();
    await mount({ ...s, disk: { ...s.disk, path: undefined } });
    expect(el().querySelectorAll('.meter-head')[1].textContent!.trim()).toBe('Disk — 512 GB');

    fixture.destroy();
    await mount({ ...s, disk: { ...s.disk, totalBytes: 0, freeBytes: -1 } });
    expect(el().querySelectorAll('.meter').length).toBe(1);
    expect(el().querySelector('.legend')).toBeNull();
  });

  // ── What keeping the limit cost ───────────────────────────────────────────

  it('says what the limit cost while a level is kept for less than its term', async () => {
    await mount(status({
      logBytes: 199.6 * GB,
      lastRemoval: { at: at(12, 13, 2), files: 6, bytes: 3.1 * GB },
      shortened: [{ level: 'Information', keptDays: 87, termDays: 90 }],
    }));

    const banner = el().querySelector('.banner')!;
    expect(banner.getAttribute('role')).toBe('status');
    expect(banner.classList.contains('err')).toBe(false);
    expect(text('.banner span')).toBe(
      'The limit was reached on 13 Dec 02:00: 6 oldest files removed (3.1 GB). Information is now kept for 87 days instead of 90.');
    expect(text('.hint')).toBe('Last removal for the limit: 13 Dec 02:00');
  });

  it('gives every shortened level its sentence, and one file and one day their singular', async () => {
    await mount(status({
      lastRemoval: { at: at(12, 13, 2), files: 1, bytes: 512 * MB },
      shortened: [{ level: 'Debug', keptDays: 1, termDays: 3 }, { level: 'Error', keptDays: 40, termDays: 90 }],
    }));

    expect(text('.banner span')).toBe(
      'The limit was reached on 13 Dec 02:00: 1 oldest file removed (0.5 GB). ' +
      'Debug is now kept for 1 day instead of 3. Error is now kept for 40 days instead of 90.');
  });

  it('keeps the date of the last removal and drops the banner once every level is whole again', async () => {
    await mount(status({ lastRemoval: { at: at(12, 13, 2), files: 6, bytes: 3.1 * GB }, shortened: [] }));

    expect(el().querySelector('.banner')).toBeNull();
    expect(text('.hint')).toBe('Last removal for the limit: 13 Dec 02:00');
  });

  // ── A limit that cannot be kept ───────────────────────────────────────────

  it('says that the last day alone does not fit, in place of what the limit cost', async () => {
    await mount(status({
      logBytes: 231 * GB,
      lastRemoval: { at: at(12, 13, 14), files: 40, bytes: 20 * GB },
      shortened: [{ level: 'Information', keptDays: 1, termDays: 90 }],
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 231 * GB, freeBytes: 100 * GB, onlyLastDay: true },
    }));

    const banners = el().querySelectorAll('.banner');
    expect(banners.length).toBe(1);
    expect(banners[0].getAttribute('role')).toBe('alert');
    expect(banners[0].classList.contains('err')).toBe(true);
    expect(text('.banner span')).toBe(
      'The limit cannot be kept: the last 24 hours of logs alone take 231 GB, more than the 200 GB limit. ' +
      'Events newer than a day are never removed for the limit — raise the limit or send fewer events.');
    expect(text('.hint')).toBe('Last removal for the limit: 13 Dec 14:00');
  });

  it('does not call it the last 24 hours when a file kept for them holds older events too', async () => {
    await mount(status({
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 0.3 * GB, freeBytes: 100 * GB, onlyLastDay: false },
      maxLogBytes: 0.2 * GB,
    }));

    expect(text('.banner span')).toBe(
      'The limit cannot be kept: the log files that hold the last 24 hours take 0.3 GB, more than the 0.2 GB limit. ' +
      'A file with an event newer than a day is never removed for the limit — raise the limit or send fewer events.');
  });

  it('writes the logs in megabytes beside a limit that is in megabytes', async () => {
    await mount(status({
      maxLogBytes: 30.7 * MB,
      logBytes: 64.2 * MB,
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 64.2 * MB, freeBytes: 100 * GB, onlyLastDay: true },
    }));

    expect(text('.meter-head')).toBe('Logs64.2 MB of 30.7 MB');
    expect(text('.banner span')).toBe(
      'The limit cannot be kept: the last 24 hours of logs alone take 64.2 MB, more than the 30.7 MB limit. ' +
      'Events newer than a day are never removed for the limit — raise the limit or send fewer events.');
  });

  it('says when it is the free space that cannot be kept', async () => {
    await mount(status({
      unkept: { at: at(12, 13, 14), size: false, leftLogBytes: 5 * GB, freeBytes: 3.2 * GB, onlyLastDay: true },
    }));

    expect(el().querySelector('.banner')!.classList.contains('err')).toBe(true);
    expect(text('.banner span')).toBe(
      'The free space cannot be kept: with every log file older than a day removed, the disk has 3.2 GB free, ' +
      'less than the 20 GB to keep. Events newer than a day are never removed for the limit — free the disk or lower the reserve.');
  });

  it('says that the disk has not given back what was removed for the free space', async () => {
    await mount(status({
      unkept: { at: at(12, 13, 14), size: false, leftLogBytes: 120 * GB, freeBytes: 15 * GB, onlyLastDay: false, unfreedBytes: 5 * GB },
    }));

    expect(el().querySelector('.banner')!.classList.contains('err')).toBe(true);
    expect(text('.banner span')).toBe(
      'The free space cannot be kept: 5 GB of log files were removed for it and the disk has not given the space back — ' +
      'it has 15 GB free, less than the 20 GB to keep. A program may still hold the removed files open, or the disk keeps snapshots. ' +
      'Nothing more is removed for the same shortfall.');
  });

  it('a disk that owes nothing is not said to, whatever else of the free space cannot be kept', async () => {
    await mount(status({
      unkept: { at: at(12, 13, 14), size: false, leftLogBytes: 5 * GB, freeBytes: 3.2 * GB, onlyLastDay: true, unfreedBytes: 0 },
    }));

    expect(text('.banner span')).toContain('with every log file older than a day removed, the disk has 3.2 GB free');
  });

  it('names the damaged files set aside when they are part of what is left over the limit', async () => {
    await mount(status({
      maxLogBytes: 40 * GB,
      logBytes: 52 * GB,
      quarantinedBytes: 50 * GB,
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 52 * GB, freeBytes: 100 * GB, onlyLastDay: false },
    }));

    expect(text('.banner span')).toBe(
      'The limit cannot be kept: the log files that are left take 52 GB, more than the 40 GB limit. ' +
      '50 GB of them are damaged files set aside (.seg.corrupt in the data directory), which are never removed for the limit — ' +
      'delete them by hand or raise the limit.');
  });

  it('does not blame damaged files there are none of, nor ones beside a last day that alone does not fit', async () => {
    await mount(status({
      maxLogBytes: 0.2 * GB,
      quarantinedBytes: 0,
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 0.3 * GB, freeBytes: 100 * GB, onlyLastDay: false },
    }));
    expect(text('.banner span')).toContain('the log files that hold the last 24 hours take 0.3 GB');

    fixture.componentInstance.status.set(status({
      maxLogBytes: 0.2 * GB,
      quarantinedBytes: 5 * MB,
      unkept: { at: at(12, 13, 14), size: true, leftLogBytes: 0.3 * GB, freeBytes: 100 * GB, onlyLastDay: true },
    }));
    await fixture.whenStable();
    expect(text('.banner span')).toContain('the last 24 hours of logs alone take 0.3 GB');
  });

  // ── Asking again ──────────────────────────────────────────────────────────

  it('asks again every minute while it is on the page, and no longer once it is gone', async () => {
    const set = vi.spyOn(globalThis, 'setInterval');
    const clear = vi.spyOn(globalThis, 'clearInterval');
    try {
      await mount();
      const call = set.mock.calls.find(c => c[1] === STORAGE_LIMIT_REFRESH_MS)!;
      expect(STORAGE_LIMIT_REFRESH_MS).toBe(60_000);
      const timer = set.mock.results[set.mock.calls.indexOf(call)].value;

      (call[0] as () => void)();   // the minute is up
      http.expectOne('/api/storage-limit').flush(status({ logBytes: 150 * GB }));
      await fixture.whenStable();
      expect(text('.meter-head')).toBe('Logs150.0 GB of 200 GB');

      fixture.destroy();
      expect(clear).toHaveBeenCalledWith(timer);
    } finally {
      set.mockRestore();
      clear.mockRestore();
    }
  });

  it('what it learns on asking again leaves an edit in the form as it is', async () => {
    await mount();
    const card = fixture.componentInstance;
    await type('sl-max', '100');

    card.refresh();
    http.expectOne('/api/storage-limit').flush(status({
      maxLogBytes: 300 * GB, logBytes: 150 * GB, lastRemoval: { at: at(12, 13, 2), files: 6, bytes: 3.1 * GB },
    }));
    await fixture.whenStable();

    expect(input('sl-max').value).toBe('100');
    expect(card.dirty()).toBe(true);
    expect(text('.meter-head')).toBe('Logs150.0 GB of 100 GB');   // the logs as they are now, against the size typed
    expect(text('.hint')).toBe('Last removal for the limit: 13 Dec 02:00');
  });

  it('with no edit, the form follows a limit somebody else saved', async () => {
    await mount();

    fixture.componentInstance.refresh();
    http.expectOne('/api/storage-limit').flush(status({ maxLogBytes: 300 * GB, minFreeBytes: 0 }));
    await fixture.whenStable();

    expect(input('sl-max').value).toBe('300');
    expect(input('sl-free').value).toBe('');
    expect(fixture.componentInstance.dirty()).toBe(false);
    expect(text('.meter-head')).toBe('Logs142.3 GB of 300 GB');
  });

  it('an answer asked for before a save does not undo what the save answered', async () => {
    await mount();
    const card = fixture.componentInstance;

    card.refresh();
    const asked = http.expectOne('/api/storage-limit');
    await type('sl-max', '100');
    await click('.card-footer .btn');
    await answerPlan();
    const put = http.expectOne(r => r.method === 'PUT');
    card.refresh();                              // and none is asked for while a save is on its way
    http.expectNone(r => r.method === 'GET');
    put.flush(status({ maxLogBytes: 100 * GB }));
    asked.flush(status({ maxLogBytes: 200 * GB }));
    await fixture.whenStable();

    expect(input('sl-max').value).toBe('100');
    expect(card.dirty()).toBe(false);
    expect(text('.meter-head')).toBe('Logs142.3 GB of 100 GB');
  });

  it('shows the card once the limit can be loaded after all, and keeps it through an answer that fails', async () => {
    await mount('fails');
    const card = fixture.componentInstance;

    card.refresh();
    http.expectOne('/api/storage-limit').flush(status());
    await fixture.whenStable();
    expect(el().querySelector('[role="alert"]')).toBeNull();
    expect(text('.meter-head')).toBe('Logs142.3 GB of 200 GB');

    card.refresh();
    http.expectOne('/api/storage-limit').flush('no', { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(text('.meter-head')).toBe('Logs142.3 GB of 200 GB');
    expect(el().querySelector('.sl-sw')).not.toBeNull();
  });

  // ── Saving ────────────────────────────────────────────────────────────────

  it('saves the sizes in bytes and shows what the server answers', async () => {
    await mount(status({ enabled: false, maxLogBytes: 0, minFreeBytes: 0 }));
    const card = fixture.componentInstance;
    expect(card.dirty()).toBe(false);

    await click('.sl-sw');
    await type('sl-max', '200');
    await type('sl-free', '0.5');
    expect(card.dirty()).toBe(true);
    await click('.card-footer .btn');

    // Asked about first, in the same bytes, and saving from the press on.
    expect(text('.card-footer .btn')).toBe('Saving…');
    expect(el().querySelector<HTMLButtonElement>('.card-footer .btn')!.disabled).toBe(true);
    const asked = await answerPlan();
    expect(asked.request.body).toEqual({ enabled: true, maxLogBytes: 214_748_364_800, minFreeBytes: 536_870_912 });
    expect(dialog()).toBeNull();

    const put = http.expectOne('/api/storage-limit');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ enabled: true, maxLogBytes: 214_748_364_800, minFreeBytes: 536_870_912 });
    expect(text('.card-footer .btn')).toBe('Saving…');
    expect(el().querySelector<HTMLButtonElement>('.card-footer .btn')!.disabled).toBe(true);

    put.flush(status({ enabled: true, maxLogBytes: 200 * GB, minFreeBytes: 0.5 * GB, logBytes: 150 * GB }));
    await fixture.whenStable();

    expect(card.dirty()).toBe(false);
    expect(text('.card-footer .btn')).toBe('Save');
    expect(text('.meter-head')).toBe('Logs150.0 GB of 200 GB');
    expect(input('sl-free').value).toBe('0.5');
    expect(el().querySelector('.save-error')).toBeNull();
  });

  it('an edit taken back is no edit', async () => {
    await mount();
    const card = fixture.componentInstance;

    await click('.sl-sw');
    expect(card.dirty()).toBe(true);
    await click('.sl-sw');
    expect(card.dirty()).toBe(false);

    await type('sl-free', '25');
    expect(card.dirty()).toBe(true);
    await type('sl-free', '20');
    expect(card.dirty()).toBe(false);
  });

  it('a size emptied is saved as none, with the limit off', async () => {
    await mount();

    await click('.sl-sw');
    await type('sl-max', '');
    await type('sl-free', '');
    await click('.card-footer .btn');

    http.expectNone('/api/storage-limit/plan');   // off, it removes nothing: there is nothing to ask
    const put = http.expectOne('/api/storage-limit');
    expect(put.request.body).toEqual({ enabled: false, maxLogBytes: 0, minFreeBytes: 0 });
    put.flush(status({ enabled: false, maxLogBytes: 0, minFreeBytes: 0 }));
    await fixture.whenStable();
  });

  it('asks for a size before it sends a limit that is on without one', async () => {
    await mount();

    await type('sl-max', '');
    await click('.card-footer .btn');

    http.expectNone('/api/storage-limit');
    http.expectNone('/api/storage-limit/plan');
    expect(text('.save-error')).toBe('Set the size to keep the log files under.');
    expect(el().querySelector('.save-error')!.getAttribute('role')).toBe('alert');

    // And lets it through once there is one.
    await type('sl-max', '100');
    await click('.card-footer .btn');
    await answerPlan();
    http.expectOne('/api/storage-limit').flush(status({ maxLogBytes: 100 * GB }));
    await fixture.whenStable();
    expect(el().querySelector('.save-error')).toBeNull();
  });

  it('does not send a reserve as large as the disk', async () => {
    await mount();

    await type('sl-free', '512');
    await click('.card-footer .btn');

    http.expectNone('/api/storage-limit');
    http.expectNone('/api/storage-limit/plan');
    expect(text('.save-error')).toBe('The free space to keep must be less than the disk, 512 GB.');

    // With the limit off the reserve is only kept for later, and is sent.
    await click('.sl-sw');
    await click('.card-footer .btn');
    http.expectOne('/api/storage-limit').flush(status({ enabled: false, minFreeBytes: 512 * GB }));
    await fixture.whenStable();
  });

  it('shows why the server refused a save, and stays unsaved', async () => {
    await mount();
    await type('sl-free', '30');
    await click('.card-footer .btn');
    await answerPlan();

    http.expectOne('/api/storage-limit').flush(
      { error: 'minFreeBytes must be less than the size of the disk, 549755813888 bytes', field: 'minFreeBytes' },
      { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(text('.save-error')).toBe('minFreeBytes must be less than the size of the disk, 549755813888 bytes');
    expect(fixture.componentInstance.dirty()).toBe(true);
    expect(el().querySelector<HTMLButtonElement>('.card-footer .btn')!.disabled).toBe(false);
  });

  it('says so when a save fails with no reason given', async () => {
    await mount();
    await type('sl-free', '30');
    await click('.card-footer .btn');
    await answerPlan();

    http.expectOne('/api/storage-limit').flush('gone', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();

    expect(text('.save-error')).toBe('Failed to save the storage limit.');
  });

  // ── A save that removes log files asks first ──────────────────────────────

  it('asks before a save that removes log files, and saves nothing until the red button', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);

    const asked = await answerPlan(plan());
    expect(asked.request.body).toEqual({ enabled: true, maxLogBytes: 100 * GB, minFreeBytes: 20 * GB });
    http.expectNone(r => r.method === 'PUT');

    // The window of the board: what goes, up to which event, and that it is for good.
    expect(text('.modal__title')).toBe('Remove 82 log files?');
    expect(dialog()!.getAttribute('aria-labelledby')).toBe(el().querySelector('.modal__title')!.id);
    expect([...el().querySelectorAll('.confirm-text')].map(p => (p.textContent ?? '').trim())).toEqual([
      'With this limit the oldest log files are removed within a minute: 82 files, 42.6\u00A0GB, with events up to 11 Oct 08:40. They cannot be restored.',
    ]);
    expect(dialogButtons().map(b => (b.textContent ?? '').trim())).toEqual(['Cancel', 'Save and remove']);
    expect(dialogButtons().map(b => b.disabled)).toEqual([false, false]);
    expect(dialogButtons()[1].classList.contains('danger')).toBe(true);
    // Not saving yet: the page waits for the answer.
    expect(text(SAVE)).toBe('Save');
    expect(fixture.componentInstance.dirty()).toBe(true);

    dialogButtons()[1].click();
    await fixture.whenStable();

    const put = http.expectOne('/api/storage-limit');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ enabled: true, maxLogBytes: 100 * GB, minFreeBytes: 20 * GB });
    // While it saves the window stays, says so on the red button, and cannot be put away.
    expect(dialogButtons().map(b => (b.textContent ?? '').trim())).toEqual(['Cancel', 'Saving…']);
    expect(dialogButtons().map(b => b.disabled)).toEqual([true, true]);
    expect(el().querySelector('.modal__header .btn-icon')).toBeNull();
    fixture.componentInstance.cancelConfirm();
    fixture.componentInstance.confirmSave();     // a second press saves nothing twice
    await fixture.whenStable();
    expect(dialog()).not.toBeNull();

    put.flush(status({ maxLogBytes: 100 * GB, logBytes: 99.7 * GB }));
    await fixture.whenStable();

    expect(dialog()).toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
    expect(text('.meter-head')).toBe('Logs99.7 GB of 100 GB');
    expect(el().querySelector('.save-error')).toBeNull();
  });

  it('saves nothing on Cancel or the cross, and leaves the form as it was typed', async () => {
    await mount();
    await type('sl-max', '100');

    for (const putAway of ['.confirm-actions .btn', '.modal__header .btn-icon']) {
      await click(SAVE);
      await answerPlan(plan());
      expect(dialog()).not.toBeNull();

      await click(putAway);

      expect(dialog()).toBeNull();
      http.expectNone(r => r.method === 'PUT');
      expect(input('sl-max').value).toBe('100');
      expect(fixture.componentInstance.dirty()).toBe(true);
      expect(text(SAVE)).toBe('Save');
      expect(el().querySelector<HTMLButtonElement>(SAVE)!.disabled).toBe(false);
      expect(el().querySelector('.save-error')).toBeNull();
    }
  });

  it('takes no press in its first moment: the second click of a double-click on Save lands in it', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    await answerPlan(plan(), false);
    expect(STORAGE_LIMIT_CONFIRM_SETTLE_MS).toBe(500);

    // On the red button, on Cancel, on the cross: nothing is saved and the window stays.
    clock += STORAGE_LIMIT_CONFIRM_SETTLE_MS - 1;
    for (const pressed of ['.confirm-actions .btn.danger', '.confirm-actions .btn', '.modal__header .btn-icon']) {
      await click(pressed);
      expect(dialog()).not.toBeNull();
      http.expectNone(r => r.method === 'PUT');
    }

    // A moment later the same presses are taken.
    clock += 1;
    await click('.confirm-actions .btn');
    expect(dialog()).toBeNull();

    await click(SAVE);
    await answerPlan(plan(), false);
    clock += STORAGE_LIMIT_CONFIRM_SETTLE_MS;
    await click('.confirm-actions .btn.danger');
    http.expectOne(r => r.method === 'PUT').flush(status({ maxLogBytes: 100 * GB }));
    await fixture.whenStable();
    expect(dialog()).toBeNull();
  });

  it('asks one question at a time: a press while the server is asked or the window is up asks nothing', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);

    fixture.componentInstance.save();            // the button is disabled; a press that got past it
    await answerPlan(plan());                    // one request, and it is answered
    expect(dialog()).not.toBeNull();

    fixture.componentInstance.save();
    await fixture.whenStable();
    http.expectNone('/api/storage-limit/plan');
    expect(dialog()).not.toBeNull();
    await click('.confirm-actions .btn');
  });

  it('saves nothing on an answer that comes after the card has gone', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    const asked = http.expectOne('/api/storage-limit/plan');

    fixture.destroy();

    expect(asked.cancelled).toBe(true);
    http.expectNone(r => r.method === 'PUT');
  });

  it('writes a whole size without a decimal, in the text and in both lines of what is left', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    await answerPlan(plan({ files: 12, bytes: 40 * GB, unkept: { size: true, leftLogBytes: 2 * GB, freeBytes: 455 * GB } }));

    expect(text('.confirm-text')).toContain(': 12 files, 40\u00A0GB, with events up to');
    expect(text('.confirm-text.still')).toBe(
      'The limit will still not be kept: 2\u00A0GB of log files are left, and they are never removed for it.');
    await click('.confirm-actions .btn');

    await type('sl-free', '470');
    await click(SAVE);
    await answerPlan(plan({ unkept: { size: false, leftLogBytes: 2 * GB, freeBytes: 455 * GB } }));
    expect(text('.confirm-text.still')).toBe(
      'The free space will still not be kept: the disk will have 455\u00A0GB free, less than the 470\u00A0GB to keep.');
    await click('.confirm-actions .btn');
  });

  it('gives one file its singular, and a count in thousands its spaces', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    await answerPlan(plan({ files: 1, bytes: 0.5 * GB, newestAt: atMinute(9, 14, 9, 12) }));

    expect(text('.modal__title')).toBe('Remove 1 log file?');
    expect(text('.confirm-text')).toBe(
      'With this limit the oldest log file is removed within a minute: 1 file, 0.5\u00A0GB, with events up to 14 Sep 09:12. It cannot be restored.');

    await click('.confirm-actions .btn');
    await click(SAVE);
    await answerPlan(plan({ files: 1271, bytes: 640.2 * GB }));

    expect(text('.modal__title')).toBe('Remove 1\u202F271 log files?');
    expect(text('.confirm-text')).toContain(': 1\u202F271 files, 640.2\u00A0GB, with events up to 11 Oct 08:40. They cannot be restored.');
    await click('.confirm-actions .btn');
  });

  it('says before the save that the limit will still not be kept', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    await answerPlan(plan({
      files: 271, bytes: 140.2 * GB, newestAt: atMinute(12, 12, 14, 31),
      unkept: { size: true, leftLogBytes: 2.1 * GB, freeBytes: 455.8 * GB },
    }));

    const lines = [...el().querySelectorAll('.confirm-text')];
    expect(lines.map(p => (p.textContent ?? '').trim())).toEqual([
      'With this limit the oldest log files are removed within a minute: 271 files, 140.2\u00A0GB, with events up to 12 Dec 14:31. They cannot be restored.',
      'The limit will still not be kept: 2.1\u00A0GB of log files are left, and they are never removed for it.',
    ]);
    expect(lines.map(p => p.classList.contains('still'))).toEqual([false, true]);
    await click('.confirm-actions .btn');
  });

  it('says before the save that the free space will still not be kept', async () => {
    await mount();
    await type('sl-free', '470');
    await click(SAVE);
    const asked = await answerPlan(plan({
      files: 271, bytes: 140.2 * GB, newestAt: atMinute(12, 12, 14, 31),
      unkept: { size: false, leftLogBytes: 2.1 * GB, freeBytes: 455.8 * GB },
    }));
    expect(asked.request.body).toEqual({ enabled: true, maxLogBytes: 200 * GB, minFreeBytes: 470 * GB });

    expect(text('.confirm-text.still')).toBe(
      'The free space will still not be kept: the disk will have 455.8\u00A0GB free, less than the 470\u00A0GB to keep.');
    await click('.confirm-actions .btn');
  });

  it('writes what is left in megabytes beside a limit that is in megabytes', async () => {
    await mount();
    await type('sl-max', '0.03');
    await click(SAVE);
    await answerPlan(plan({ files: 2, bytes: 3.4 * MB, unkept: { size: true, leftLogBytes: 64.2 * MB, freeBytes: 315.6 * GB } }));

    expect(text('.confirm-text')).toContain(': 2 files, 3.4\u00A0MB, with events up to');
    expect(text('.confirm-text.still')).toBe(
      'The limit will still not be kept: 64.2\u00A0MB of log files are left, and they are never removed for it.');
    await click('.confirm-actions .btn');
  });

  it('saves without a question a limit that removes no more than the one in force', async () => {
    await mount();
    await type('sl-max', '300');

    // Three files are due by the limit in force already: a larger limit takes none the other keeps.
    for (const due of [plan({ files: 3, savedFiles: 3 }), plan({ files: 2, savedFiles: 3 }), nothingMore]) {
      await click(SAVE);
      await answerPlan(due);

      expect(dialog()).toBeNull();
      http.expectOne(r => r.method === 'PUT').flush(status({ maxLogBytes: 300 * GB }));
      await fixture.whenStable();
    }

    // And one file more than the limit in force takes is a question.
    await type('sl-max', '250');
    await click(SAVE);
    await answerPlan(plan({ files: 4, savedFiles: 3 }));
    expect(text('.modal__title')).toBe('Remove 4 log files?');
    await click('.confirm-actions .btn');
  });

  it('saves nothing when the server cannot count what would go', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);

    http.expectOne('/api/storage-limit/plan').flush('no', { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();

    http.expectNone(r => r.method === 'PUT');
    expect(dialog()).toBeNull();
    expect(text('.save-error')).toBe('Failed to save the storage limit.');
    expect(text(SAVE)).toBe('Save');
    expect(el().querySelector<HTMLButtonElement>(SAVE)!.disabled).toBe(false);
    expect(fixture.componentInstance.dirty()).toBe(true);
  });

  it('says its one sentence when the server cannot count yet, whatever the server says of it', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);

    http.expectOne('/api/storage-limit/plan').flush(
      { error: 'The server is still reading its log files after a start. Try again in a moment.' },
      { status: 503, statusText: 'Service Unavailable' });
    await fixture.whenStable();

    http.expectNone(r => r.method === 'PUT');
    expect(dialog()).toBeNull();
    expect(text('.save-error')).toBe('Failed to save the storage limit.');
    expect(fixture.componentInstance.dirty()).toBe(true);
    expect(el().querySelector<HTMLButtonElement>(SAVE)!.disabled).toBe(false);
  });

  it('says in the server\'s words why a limit asked about cannot be saved', async () => {
    await mount();
    await type('sl-max', '0.0005');
    await click(SAVE);

    http.expectOne('/api/storage-limit/plan').flush(
      { error: 'maxLogBytes must be at least 1048576 bytes while the limit is on', field: 'maxLogBytes' },
      { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    http.expectNone(r => r.method === 'PUT');
    expect(text('.save-error')).toBe('maxLogBytes must be at least 1048576 bytes while the limit is on');
    expect(dialog()).toBeNull();

    // The next press starts clean.
    await type('sl-max', '100');
    await click(SAVE);
    expect(el().querySelector('.save-error')).toBeNull();
    await answerPlan();
    http.expectOne(r => r.method === 'PUT').flush(status({ maxLogBytes: 100 * GB }));
    await fixture.whenStable();
  });

  it('puts the window away and says so when the save from it fails', async () => {
    await mount();
    await type('sl-max', '100');
    await click(SAVE);
    await answerPlan(plan());
    dialogButtons()[1].click();
    await fixture.whenStable();

    http.expectOne(r => r.method === 'PUT').flush('gone', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();

    expect(dialog()).toBeNull();
    expect(text('.save-error')).toBe('Failed to save the storage limit.');
    expect(fixture.componentInstance.dirty()).toBe(true);
    expect(el().querySelector<HTMLButtonElement>(SAVE)!.disabled).toBe(false);
  });

  it('says under the meters what the limit removes, for which of the two, and what it never does', async () => {
    await mount();

    expect(text('.sublabel')).toBe(
      'When logs pass the limit, the oldest events are removed first, whatever their level or service, until they fit. ' +
      'The same is done when the disk has less free space than set, and events newer than a day are never removed for either. ' +
      'Checked every hour and whenever the disk runs low.');
  });

  // ── Who may set it, and a load that fails ─────────────────────────────────

  it('shows the limit to somebody who may not set it, with nothing to change', async () => {
    admin.set(false);
    await mount();

    expect(el().querySelector<HTMLButtonElement>('.sl-sw')!.disabled).toBe(true);
    expect(input('sl-max').disabled).toBe(true);
    expect(input('sl-free').disabled).toBe(true);
    expect(el().querySelector('.card-footer')).toBeNull();
    expect(text('.meter-head')).toBe('Logs142.3 GB of 200 GB');
  });

  it('says that the limit could not be loaded', async () => {
    await mount('fails');

    expect(text('[role="alert"]')).toBe('The storage limit could not be loaded.');
    expect(el().querySelector('.sl-sw')).toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  // ── Sizes ─────────────────────────────────────────────────────────────────

  it('writes a size in the unit that does not read as nothing', () => {
    expect(fmtDiskSize(142.3 * GB)).toBe('142.3 GB');
    expect(fmtDiskSize(0.6 * GB)).toBe('0.6 GB');
    expect(fmtDiskSize(0.05 * GB)).toBe('0.1 GB');
    expect(fmtDiskSize(0.05 * GB - 1)).toBe('51.2 MB');
    expect(fmtDiskSize(4.2 * MB)).toBe('4.2 MB');
    expect(fmtDiskSize(0.05 * MB - 1)).toBe('51 KB');
    expect(fmtDiskSize(1023)).toBe('1023 B');
    expect(fmtDiskSize(0)).toBe('0 B');
    expect(fmtDiskSize(-1)).toBe('0 B');

    expect(fmtRoundSize(200 * GB)).toBe('200 GB');
    expect(fmtRoundSize(0.5 * GB)).toBe('0.5 GB');
    expect(fmtRoundSize(476.94 * GB)).toBe('476.9 GB');
    expect(fmtRoundSize(4.2 * MB)).toBe('4.2 MB');

    // Beside a limit: in the limit's unit when that is megabytes, in its own otherwise.
    expect(fmtBeside(64.2 * MB, 30.7 * MB)).toBe('64.2 MB');
    expect(fmtBeside(3 * GB, 30.7 * MB)).toBe('3072.0 MB');
    expect(fmtBeside(64.2 * MB, 0.05 * GB)).toBe('0.1 GB');
    expect(fmtBeside(64.2 * MB, 0.05 * GB - 1)).toBe('64.2 MB');
    expect(fmtBeside(64.2 * MB, 0.05 * MB - 1)).toBe('0.1 GB');
    expect(fmtBeside(20 * 1024, 30.7 * MB)).toBe('20 KB');
    expect(fmtBeside(231 * GB, 200 * GB, true)).toBe('231 GB');
    expect(fmtBeside(231 * GB, 200 * GB)).toBe('231.0 GB');
  });
});
