import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { DatePipe } from '@angular/common';
import { LucideAngularModule } from 'lucide-angular';
import { SectionComponent } from '../../../../shared/components/ui';
import { ApiService } from '../../../../core/services/api.service';
import { UpdateStatusDto } from '../../../../core/models/update.model';

@Component({
  selector: 'app-updates-section',
  imports: [LucideAngularModule, SectionComponent, DatePipe],
  templateUrl: './updates-section.html',
  styleUrl: './updates-section.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class UpdatesSectionComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly destroyRef = inject(DestroyRef);

  readonly loading = signal(true);
  readonly checking = signal(false);
  /** A download/apply POST is in flight (before the server phase reflects it). */
  readonly busy = signal(false);
  readonly status = signal<UpdateStatusDto | null>(null);
  readonly actionError = signal<string | null>(null);
  /** True once the server came back with a NEW version after an install. */
  readonly updated = signal(false);
  /** Set right after the install POST is accepted (server restarts shortly). */
  readonly installing = signal(false);

  /** Server-side self-update phase; 'idle' until a download starts. */
  readonly phase = computed(() => this.status()?.downloadPhase ?? 'idle');

  readonly canDownload = computed(() => {
    const s = this.status();
    return !!s && s.updateAvailable && s.canSelfUpdate && !this.busy()
        && (this.phase() === 'idle' || this.phase() === 'failed'
            // Downloaded and overtaken by a newer release: there is nothing to install, so load that one.
            || (this.phase() === 'ready' && s.downloadedVersion !== s.latestVersion));
  });

  /** Docker with a Watchtower beside it: one button does the whole update. */
  readonly offersContainerUpdate = computed(() => {
    const s = this.status();
    return !!s && s.updateAvailable && s.canUpdateContainer && !this.installing()
        && (this.phase() === 'idle' || this.phase() === 'failed');
  });

  /** The verified installer on disk matches the latest release — awaiting approval. */
  readonly readyToInstall = computed(() => {
    const s = this.status();
    return !!s && this.phase() === 'ready' && s.downloadedVersion === s.latestVersion
        && !this.installing();
  });

  readonly progressPct = computed(() => {
    const s = this.status();
    if (!s || s.downloadTotalBytes <= 0) return 0;
    return Math.min(100, Math.round((s.downloadedBytes / s.downloadTotalBytes) * 100));
  });

  /** Platform-specific how-to shown when an update exists but the buttons can't do it. */
  readonly manualHint = computed<string | null>(() => {
    const s = this.status();
    if (!s || !s.updateAvailable || s.canSelfUpdate || s.canUpdateContainer) return null;
    return s.platform === 'docker'
      ? 'Docker installs update by pulling the new image — point the container at the :latest tag, or add the Watchtower service from install/docker/docker-compose.example.yml to update from this page.'
      : 'Download the new linux-x64 tar.gz from the release and re-run install.sh.';
  });

  private pollTimer: ReturnType<typeof setInterval> | null = null;

  ngOnInit(): void {
    this.refresh(() => this.loading.set(false));
    this.destroyRef.onDestroy(() => this.stopPolling());
  }

  private refresh(done?: () => void): void {
    this.api.getUpdateStatus().subscribe({
      next: s => { this.accept(s); done?.(); },
      error: () => done?.(),
    });
  }

  /** Shows a status and joins what the server is in the middle of: whoever started it may be gone. */
  private accept(s: UpdateStatusDto): void {
    this.status.set(this.withKnownRelease(s));
    if (s.downloadPhase === 'downloading') this.pollDownload();
    if (s.downloadPhase === 'installing' && !this.installing()) this.awaitRestart(s.currentVersion);
  }

  /**
   * A server that has just started, or that cannot reach GitHub, knows of no release and would pass
   * for up to date. For the same build, what the page has seen of the release still holds.
   */
  private withKnownRelease(s: UpdateStatusDto): UpdateStatusDto {
    const known = this.status();
    if (s.latestVersion || !known?.latestVersion || known.currentVersion !== s.currentVersion) return s;
    const { latestVersion, updateAvailable, releaseUrl, publishedAt } = known;
    return { ...s, latestVersion, updateAvailable, releaseUrl, publishedAt };
  }

  checkNow(): void {
    this.checking.set(true);
    this.api.checkForUpdates().subscribe({
      next: s => { this.accept(s); this.checking.set(false); },
      error: () => this.checking.set(false),
    });
  }

  /** Phase 1: download + verify. No restart — safe to run any time. */
  download(): void {
    this.busy.set(true);
    this.actionError.set(null);
    this.api.downloadUpdate().subscribe({
      next: () => { this.busy.set(false); this.pollDownload(); },
      error: err => {
        this.busy.set(false);
        this.actionError.set(err?.error?.message ?? 'Download failed to start.');
      },
    });
  }

  /** Phase 2 — the explicit approval: run the installer, server restarts. */
  install(): void {
    const s = this.status();
    if (!s?.downloadedVersion) return;
    if (!confirm(`Install ${s.downloadedVersion} now? The server will restart and be briefly unavailable.`)) return;
    this.apply(s.currentVersion);
  }

  /** Docker: one click, one approval — Watchtower pulls the image and replaces the container. */
  updateContainer(): void {
    const s = this.status();
    if (!s?.latestVersion) return;
    if (!confirm(`Update to ${s.latestVersion} now? The server will restart and be briefly unavailable.`)) return;
    this.apply(s.currentVersion);
  }

  private apply(fromVersion: string): void {
    this.busy.set(true);
    this.actionError.set(null);
    this.api.applyUpdate().subscribe({
      next: () => {
        this.busy.set(false);
        this.awaitRestart(fromVersion);
      },
      error: err => {
        this.busy.set(false);
        this.actionError.set(err?.error?.message ?? 'Install failed to start.');
        this.refresh();
      },
    });
  }

  /** Fast poll while the server downloads — drives the progress bar. */
  private pollDownload(): void {
    this.stopPolling();
    if (this.destroyRef.destroyed) return;   // the answer came after the page was left
    const timer = this.pollTimer = setInterval(() => {
      this.api.getUpdateStatus().subscribe({
        next: s => {
          if (this.pollTimer !== timer) return;   // overtaken by the answer that ended the download
          this.status.set(s);
          if (s.downloadPhase !== 'downloading') this.stopPolling();
        },
        error: () => { /* transient — keep polling */ },
      });
    }, 700);
  }

  private awaitRestart(fromVersion: string): void {
    this.installing.set(true);
    this.pollUntilRestarted(fromVersion);
  }

  /**
   * The installer stops the server mid-update, so requests fail for a while —
   * keep polling quietly until it answers with a different version, then flag
   * success (a reload picks up the freshly served SPA).
   *
   * "Installing" is always the old process, whatever its version: the page may
   * have been open since before an earlier update.
   *
   * The same version in any phase but "installing" is an update that came to
   * nothing: "failed" carries the reason; anything else is a server that was
   * restarted as it was — Watchtower, for one, starts the old container again
   * when the new one does not start. Say so and offer the button again.
   */
  private pollUntilRestarted(fromVersion: string): void {
    this.stopPolling();
    if (this.destroyRef.destroyed) return;
    const startedAt = Date.now();
    const end = () => { this.stopPolling(); this.installing.set(false); };
    // Read, then give up: a laptop that slept past the limit still sees how it ended.
    // Longer than the server's own wait for Watchtower (WatchtowerUpdater.Deadline), so that its reason comes first.
    const giveUp = () => {
      if (this.pollTimer !== timer || Date.now() - startedAt <= 12 * 60 * 1000) return;
      end();
      this.actionError.set('No new version answered within 12 minutes.' + this.seeLog());
      this.status.update(known => known && { ...known, downloadPhase: 'idle' });
    };

    const timer = this.pollTimer = setInterval(() => {
      this.api.getUpdateStatus().subscribe({
        next: s => {
          if (this.pollTimer !== timer) return;   // overtaken by the answer that ended the wait
          if (s.downloadPhase === 'installing') {
            fromVersion = s.currentVersion;
            giveUp();
          } else if (s.currentVersion !== fromVersion) {
            end();
            this.status.set(s);
            this.updated.set(true);
          } else if (s.downloadPhase === 'failed') {
            end();
            this.status.set(s);
          } else {
            end();
            this.actionError.set(`The server restarted and is still on ${s.currentVersion}: the update did not take.` + this.seeLog());
            this.accept(s);
            this.checkNow();   // it has not looked at the releases since its start
          }
        },
        error: giveUp,   // the server is restarting — expected
      });
    }, 5000);
  }

  private seeLog(): string {
    return this.status()?.platform === 'docker' ? ' See Watchtower\'s log.' : '';
  }

  reload(): void {
    window.location.reload();
  }

  mb(bytes: number): string {
    return (bytes / 1048576).toFixed(1);
  }

  private stopPolling(): void {
    if (this.pollTimer !== null) { clearInterval(this.pollTimer); this.pollTimer = null; }
  }
}
