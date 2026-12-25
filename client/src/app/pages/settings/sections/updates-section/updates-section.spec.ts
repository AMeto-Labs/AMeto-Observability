import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { CheckCircle, LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { UpdateStatusDto } from '../../../../core/models/update.model';
import { UpdatesSectionComponent } from './updates-section';

const STATUS = '/api/system/update';
const APPLY = '/api/system/update/apply';

/** A container with a Watchtower beside it and a newer release out. */
const DOCKER: UpdateStatusDto = {
  currentVersion: '1.0.7.161', latestVersion: 'v1.0.7.162', updateAvailable: true,
  releaseUrl: 'https://example.test/release', publishedAt: '2026-12-26T06:00:00Z', checkedAt: '2026-12-26T07:00:00Z',
  checkError: null, platform: 'docker', canSelfUpdate: false, canUpdateContainer: true,
  downloadPhase: 'idle', downloadedBytes: 0, downloadTotalBytes: 0, downloadedVersion: null, downloadError: null,
};

/** The Linux service: it downloads the release itself and installs it on a second click. */
const LINUX: Partial<UpdateStatusDto> = { platform: 'linux', canSelfUpdate: true, canUpdateContainer: false };

describe('Settings → Updates', () => {
  let fixture: ComponentFixture<UpdatesSectionComponent>;
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({
      imports: [UpdatesSectionComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons, CheckCircle }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    fixture.destroy();
    http.verify();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  function open(status: Partial<UpdateStatusDto> = {}): void {
    fixture = TestBed.createComponent(UpdatesSectionComponent);
    fixture.detectChanges();
    answer(status);
  }

  /** Answers the status request in flight. */
  function answer(status: Partial<UpdateStatusDto>): void {
    http.expectOne(STATUS).flush({ ...DOCKER, ...status });
    fixture.detectChanges();
  }

  const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');
  const buttons = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('button')];
  const button = (label: string) => buttons().find(b => b.textContent!.trim() === label);

  function click(label: string): void {
    button(label)!.click();
    fixture.detectChanges();
  }

  function tick(): void {
    vi.advanceTimersByTime(5000);
  }

  it('offers one button, and neither the two steps nor the hint', () => {
    open();

    expect(button('Update to v1.0.7.162')).toBeDefined();
    expect(button('Download v1.0.7.162')).toBeUndefined();
    expect(text()).toContain('New version available');
    expect(text()).not.toContain('two-step');
    expect(text()).not.toContain('Docker installs update by');
  });

  it('says nothing of the two steps before it knows the platform', () => {
    fixture = TestBed.createComponent(UpdatesSectionComponent);
    fixture.detectChanges();

    expect(text()).toContain('Loading…');
    expect(text()).not.toContain('two-step');
    answer({});
  });

  it('keeps the hint, and no button, where there is no Watchtower to ask', () => {
    open({ canUpdateContainer: false });

    expect(button('Update to v1.0.7.162')).toBeUndefined();
    expect(text()).toContain('Docker installs update by pulling the new image');
  });

  it('offers nothing when the server is up to date', () => {
    open({ updateAvailable: false, latestVersion: 'v1.0.7.161' });

    expect(buttons().map(b => b.textContent!.trim())).toEqual(['Check now']);
  });

  it('asks before it updates, and a no sends nothing', () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    open();
    click('Update to v1.0.7.162');

    expect(confirm).toHaveBeenCalledWith('Update to v1.0.7.162 now? The server will restart and be briefly unavailable.');
    http.expectNone(APPLY);
  });

  it('waits through the restart and says the version it came back with', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });
    fixture.detectChanges();

    expect(text()).toContain('Updating to v1.0.7.162 — the server will restart…');
    expect(button('Update to v1.0.7.162')).toBeUndefined();
    expect(button('Check now')!.disabled).toBe(true);

    tick();
    answer({ downloadPhase: 'installing' });
    expect(text()).toContain('Updating to v1.0.7.162');

    // The container is gone, and then the new one is not listening yet.
    tick();
    http.expectOne(STATUS).error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(text()).toContain('Updating to v1.0.7.162');

    tick();
    answer({ currentVersion: '1.0.7.162', updateAvailable: false });
    expect(text()).toContain('Updated to 1.0.7.162 — reload to load the new UI');
    expect(button('Reload')).toBeDefined();

    tick();
    http.expectNone(STATUS);
  });

  it('shows why the container stayed, and offers the button again', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });
    tick();
    answer({ downloadPhase: 'failed', downloadError: 'Watchtower found no newer image.' });

    expect(text()).toContain('Watchtower found no newer image.');
    expect(text()).not.toContain('Updating to');
    expect(button('Update to v1.0.7.162')!.disabled).toBe(false);

    tick();
    http.expectNone(STATUS);
  });

  it('says so when the old container came back instead of the new one', () => {
    // The new one did not start, and Watchtower started the old one again: a fresh process that
    // knows nothing of the update.
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });
    tick();
    http.expectOne(STATUS).error(new ProgressEvent('error'));
    tick();
    answer({ downloadPhase: 'idle', updateAvailable: false, latestVersion: null });

    expect(text()).toContain('The server restarted and is still on 1.0.7.161: the update did not take. See Watchtower\'s log.');
    expect(text()).not.toContain('Updating to');
    // That process has not looked at the releases yet. The button is back all the same…
    expect(text()).not.toContain('Up to date');
    expect(button('Update to v1.0.7.162')).toBeDefined();
    // …and stays once it has looked, with the reason beside it.
    http.expectOne(`${STATUS}/check`).flush(DOCKER);
    fixture.detectChanges();
    expect(button('Update to v1.0.7.162')).toBeDefined();
    expect(button('Check now')!.disabled).toBe(false);
    expect(text()).toContain('the update did not take');

    tick();
    http.expectNone(STATUS);
  });

  it('keeps the button when that server cannot reach GitHub either', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });
    tick();
    const fresh = { downloadPhase: 'idle', updateAvailable: false, latestVersion: null, releaseUrl: null, publishedAt: null } as const;
    answer(fresh);
    expect(button('Update to v1.0.7.162')!.disabled).toBe(true);   // until it has looked
    http.expectOne(`${STATUS}/check`).flush({ ...DOCKER, ...fresh, checkError: 'GitHub API returned 403' });
    fixture.detectChanges();

    expect(text()).toContain('the update did not take');
    expect(text()).not.toContain('Up to date');
    expect(button('Update to v1.0.7.162')!.disabled).toBe(false);
  });

  it('left open across an earlier update, waits for the new version and not for another one', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open({ currentVersion: '1.0.7.160' });
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });
    tick();
    answer({ currentVersion: '1.0.7.161', downloadPhase: 'installing' });
    expect(text()).toContain('Updating to v1.0.7.162');

    tick();
    answer({ currentVersion: '1.0.7.162', updateAvailable: false });
    expect(text()).toContain('Updated to 1.0.7.162');
  });

  it('gives up after twelve minutes, and not before it has asked once more', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });

    // The laptop slept through the whole update.
    vi.setSystemTime(Date.now() + 60 * 60 * 1000);
    tick();
    answer({ currentVersion: '1.0.7.162', updateAvailable: false });
    expect(text()).toContain('Updated to 1.0.7.162');
  });

  it('stops asking after twelve minutes without an answer', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'ok' });

    // The server may take eleven to find the reason: the page waits longer than that.
    vi.setSystemTime(Date.now() + 11.5 * 60 * 1000);
    tick();
    http.expectOne(STATUS).error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(text()).toContain('Updating to v1.0.7.162');

    vi.setSystemTime(Date.now() + 60 * 1000);
    tick();
    http.expectOne(STATUS).error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(button('Update to v1.0.7.162')).toBeDefined();
    expect(text()).toContain('No new version answered within 12 minutes. See Watchtower\'s log.');

    tick();
    http.expectNone(STATUS);
  });

  it('joins an update another admin started, found by Check now', () => {
    open();
    click('Check now');
    http.expectOne(`${STATUS}/check`).flush({ ...DOCKER, downloadPhase: 'installing' });
    fixture.detectChanges();
    expect(text()).toContain('Updating to v1.0.7.162');

    tick();
    answer({ currentVersion: '1.0.7.162', updateAvailable: false });
    expect(text()).toContain('Updated to 1.0.7.162');
  });

  it('asks nothing more once the page is left, whatever the answer in flight says', () => {
    fixture = TestBed.createComponent(UpdatesSectionComponent);
    fixture.detectChanges();
    const inFlight = http.expectOne(STATUS);
    fixture.destroy();
    inFlight.flush({ ...DOCKER, downloadPhase: 'installing' });

    tick();
    http.expectNone(STATUS);
  });

  it('shows the server’s refusal of the click', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    open();
    click('Update to v1.0.7.162');
    http.expectOne(APPLY).flush({ message: 'Already on the latest version.' }, { status: 400, statusText: 'Bad Request' });
    answer({});

    expect(text()).toContain('Already on the latest version.');
  });

  it('opened in the middle of an update, waits for the restart as well', () => {
    open({ downloadPhase: 'installing' });
    expect(text()).toContain('Updating to v1.0.7.162');

    tick();
    answer({ currentVersion: '1.0.7.162', updateAvailable: false });
    expect(text()).toContain('Updated to 1.0.7.162');
  });

  it('having joined an update that never ends, does not wait for ever', () => {
    open({ downloadPhase: 'installing' });
    vi.setSystemTime(Date.now() + 13 * 60 * 1000);
    tick();
    answer({ downloadPhase: 'installing' });

    expect(text()).not.toContain('Updating to');
    expect(text()).toContain('No new version answered within 12 minutes.');
    expect(button('Update to v1.0.7.162')!.disabled).toBe(false);
    tick();
    http.expectNone(STATUS);
  });

  it('leaves the two steps of the other platforms as they were', () => {
    open(LINUX);

    expect(text()).toContain('Updating is two-step');
    expect(button('Download v1.0.7.162')).toBeDefined();
    expect(button('Update to v1.0.7.162')).toBeUndefined();
  });

  it('offers to install what is downloaded and is still the latest', () => {
    open({ ...LINUX, downloadPhase: 'ready', downloadedVersion: 'v1.0.7.162' });

    expect(text()).toContain('v1.0.7.162 downloaded & verified');
    expect(button('Install & restart')!.disabled).toBe(false);
    expect(button('Download v1.0.7.162')).toBeUndefined();
  });

  it('a download overtaken by a newer release does not lock the button', () => {
    open({ ...LINUX, downloadPhase: 'ready', downloadedVersion: 'v1.0.7.161' });

    expect(button('Install & restart')).toBeUndefined();
    expect(button('Download v1.0.7.162')!.disabled).toBe(false);
    click('Download v1.0.7.162');
    http.expectOne(`${STATUS}/download`).flush({ message: 'Downloading v1.0.7.162…' });
    vi.advanceTimersByTime(700);
    answer({ ...LINUX, downloadPhase: 'downloading', downloadedVersion: 'v1.0.7.162' });
    expect(text()).toContain('Downloading v1.0.7.162');
  });

  it('names the version it is downloading, not the one released meanwhile', () => {
    open({ ...LINUX, downloadPhase: 'downloading', downloadedVersion: 'v1.0.7.161' });

    expect(text()).toContain('Downloading v1.0.7.161');
  });

  it('a late answer does not bring a finished download back', () => {
    open({ ...LINUX, downloadPhase: 'downloading', downloadedVersion: 'v1.0.7.162' });
    vi.advanceTimersByTime(1400);
    const [late, last] = http.match(STATUS);
    last.flush({ ...DOCKER, ...LINUX, downloadPhase: 'ready', downloadedVersion: 'v1.0.7.162' });
    late.flush({ ...DOCKER, ...LINUX, downloadPhase: 'downloading', downloadedVersion: 'v1.0.7.162' });
    fixture.detectChanges();

    expect(button('Install & restart')).toBeDefined();
    vi.advanceTimersByTime(1400);
    http.expectNone(STATUS);
  });
});
