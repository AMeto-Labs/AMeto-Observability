import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import { ModalComponent, SectionComponent } from '../../../../../shared/components/ui';
import { ApiService } from '../../../../../core/services/api.service';
import { AuthService } from '../../../../../core/services/auth.service';
import { StorageLimitPlan, StorageLimitRequest, StorageLimitStatus } from '../../../../../core/models/storage-limit.model';
import { fmtPoint } from '../../../../../shared/utils/time-range';
import { fmtCount } from '../delete-events-card/delete-events-card';

const GB = 1024 ** 3;
const MB = 1024 ** 2;

/** How often the card asks again: the limit removes within a minute of a save, and on its own hour. */
export const STORAGE_LIMIT_REFRESH_MS = 60_000;

/**
 * How long the window takes no press after it comes up. It opens when the server answers, a moment
 * after the press on Save, and the second click of a double-click lands wherever it opened.
 */
export const STORAGE_LIMIT_CONFIRM_SETTLE_MS = 500;

/** `142.3 GB`, and below a twentieth of a gigabyte `4.2 MB`, `812 KB`, `90 B`: a size that never reads `0.0 GB`. */
export function fmtDiskSize(bytes: number): string {
  const b = Math.max(0, bytes);
  if (b >= 0.05 * GB) return `${(b / GB).toFixed(1)} GB`;
  if (b >= 0.05 * MB) return `${(b / MB).toFixed(1)} MB`;
  if (b >= 1024) return `${Math.round(b / 1024)} KB`;
  return `${Math.round(b)} B`;
}

/** A size somebody set or a disk has, without a decimal it does not need: `200 GB`, `0.5 GB`, `476.9 GB`. */
export function fmtRoundSize(bytes: number): string {
  return bytes >= 0.05 * GB ? `${+(bytes / GB).toFixed(1)} GB` : fmtDiskSize(bytes);
}

/**
 * A size written beside a limit it is measured against. A limit small enough to be written in
 * megabytes has the size in megabytes too: `64.2 MB of 30.7 MB`, not `0.1 GB of 30.7 MB`.
 */
export function fmtBeside(bytes: number, limit: number, round = false): string {
  if (limit < 0.05 * GB && limit >= 0.05 * MB && bytes >= 0.05 * MB) return `${(bytes / MB).toFixed(1)} MB`;
  return round ? fmtRoundSize(bytes) : fmtDiskSize(bytes);
}

/** A size that stays on one line: the number is not parted from its unit where the text wraps. */
const whole = (size: string): string => size.replace(' ', '\u00A0');

/** Bytes as the gigabytes a size input shows: at most three decimals, none it does not need. */
function toGb(bytes: number): number | null {
  return bytes > 0 ? +(bytes / GB).toFixed(3) : null;
}

function toBytes(gb: number | null): number {
  return gb !== null && Number.isFinite(gb) ? Math.round(gb * GB) : 0;
}

interface DiskPart {
  name: string;
  bytes: number;
  size: string;
  width: number;
  cls: string;
}

/**
 * Settings → Retention, the card "Storage limit": a size the log files are kept under and the
 * free space the disk is kept at, with what the logs and the disk take now and what keeping the
 * limit has cost. Its unsaved edits are read by the section it sits in (`dirty`).
 *
 * A limit that is on is not saved at once: the server is asked first what it would remove, and
 * when that is a file the limit in force keeps, a window says how many go and up to which event —
 * nothing is saved until its red button. The count is of the moment the window opens; the limit
 * removes within a minute of the save, and what arrives in between may cost a file or two more.
 */
@Component({
  selector: 'app-storage-limit-card',
  imports: [LucideAngularModule, FormsModule, SectionComponent, ModalComponent],
  templateUrl: './storage-limit-card.html',
  styleUrl: './storage-limit-card.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StorageLimitCardComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly auth = inject(AuthService);
  private readonly destroyRef = inject(DestroyRef);

  /** Counts the saves: an answer asked for before one is not what the card shows after it. */
  private saves = 0;

  /** Only an administrator may set the limit: the server refuses anybody else. */
  readonly canEdit = this.auth.isAdmin;

  readonly status = signal<StorageLimitStatus | null>(null);
  readonly loadFailed = signal(false);
  readonly saving = signal(false);
  /** Why the last save was refused. */
  readonly saveError = signal<string | null>(null);
  /** The limit Save was pressed with and what it would remove, while the window asks about it. */
  readonly confirming = signal<{ limit: StorageLimitRequest; plan: StorageLimitPlan } | null>(null);
  /** The clock the window's first moment is measured by, in milliseconds; a test puts its own in. */
  clock: () => number = () => performance.now();
  /** When the window came up, by that clock. */
  private shownAt = 0;

  readonly enabled = signal(false);
  readonly maxGb = signal<number | null>(null);
  readonly minFreeGb = signal<number | null>(null);

  /** The limit as last loaded or saved, in the form's own terms. */
  private readonly saved = signal<{ enabled: boolean; maxGb: number | null; minFreeGb: number | null } | null>(null);

  readonly dirty = computed(() => {
    const s = this.saved();
    return !!s && (s.enabled !== this.enabled() || s.maxGb !== this.maxGb() || s.minFreeGb !== this.minFreeGb());
  });

  /** The "Logs" meter: shown while the form has a limit that is on, against the size typed there. */
  readonly logsMeter = computed(() => {
    const s = this.status();
    const limit = toBytes(this.maxGb());
    if (!s || !this.enabled() || limit <= 0) return null;
    const logs = s.logBytes;
    const text = `${fmtBeside(logs, limit)} of ${fmtRoundSize(limit)}`;
    // Past the limit the bar is the logs, and the mark shows where the limit lies in them.
    return logs > limit
      ? { text, fill: (limit / logs) * 100, over: (1 - limit / logs) * 100, mark: (limit / logs) * 100 }
      : { text, fill: (logs / limit) * 100, over: 0, mark: 100 };
  });

  readonly diskTitle = computed(() => {
    const d = this.status()?.disk;
    if (!d || d.totalBytes <= 0) return null;
    return d.path ? `Disk ${d.path} — ${fmtRoundSize(d.totalBytes)}` : `Disk — ${fmtRoundSize(d.totalBytes)}`;
  });

  readonly diskParts = computed<DiskPart[]>(() => {
    const d = this.status()?.disk;
    if (!d || d.totalBytes <= 0) return [];
    const part = (name: string, bytes: number, cls: string): DiskPart =>
      ({ name, bytes, size: fmtDiskSize(bytes), width: (Math.max(0, bytes) / d.totalBytes) * 100, cls });
    return [
      part('Logs', d.logsBytes, 'p-logs'),
      part('Traces', d.tracesBytes, 'p-traces'),
      part('Metrics', d.metricsBytes, 'p-metrics'),
      part('Database', d.databaseBytes, 'p-db'),
      part('Other', d.otherBytes, 'p-other'),
      part('Free', d.freeBytes, 'p-free'),
    ];
  });

  readonly lastRemoval = computed(() => {
    const r = this.status()?.lastRemoval;
    return r ? fmtPoint(new Date(r.at), new Date()) : 'never';
  });

  /**
   * What keeping the limit cost: said while a level is kept for less than its term. The page shows
   * it only when the limit can be kept; one that cannot has its own banner in this one's place.
   */
  readonly reachedBanner = computed(() => {
    const s = this.status();
    if (!s?.lastRemoval || s.shortened.length === 0) return null;
    const r = s.lastRemoval;
    const files = r.files === 1 ? '1 oldest file' : `${r.files} oldest files`;
    const terms = s.shortened
      .map(t => `${t.level} is now kept for ${t.keptDays} ${t.keptDays === 1 ? 'day' : 'days'} instead of ${t.termDays}.`)
      .join(' ');
    return `The limit was reached on ${fmtPoint(new Date(r.at), new Date())}: ${files} removed (${fmtRoundSize(r.bytes)}). ${terms}`;
  });

  /** The limit could not be kept at the last pass: nothing of the last day is removed for it. */
  readonly unkeptBanner = computed(() => {
    const s = this.status();
    const u = s?.unkept;
    if (!s || !u) return null;
    if (!u.size) {
      // Removed, and not free space: more would go for nothing, so nothing more does.
      if ((u.unfreedBytes ?? 0) > 0)
        return `The free space cannot be kept: ${fmtRoundSize(u.unfreedBytes!)} of log files were removed for it and the disk has not given ` +
          `the space back — it has ${fmtBeside(u.freeBytes, s.minFreeBytes, true)} free, less than the ${fmtRoundSize(s.minFreeBytes)} to keep. ` +
          'A program may still hold the removed files open, or the disk keeps snapshots. Nothing more is removed for the same shortfall.';
      return `The free space cannot be kept: with every log file older than a day removed, the disk has ${fmtBeside(u.freeBytes, s.minFreeBytes, true)} free, ` +
        `less than the ${fmtRoundSize(s.minFreeBytes)} to keep. Events newer than a day are never removed for the limit — ` +
        'free the disk or lower the reserve.';
    }
    // Damaged files set aside are counted and stay: with them in the way, "send fewer events" is no advice.
    const aside = s.quarantinedBytes ?? 0;
    if (!u.onlyLastDay && aside > 0)
      return `The limit cannot be kept: the log files that are left take ${fmtBeside(u.leftLogBytes, s.maxLogBytes, true)}, more than the ` +
        `${fmtRoundSize(s.maxLogBytes)} limit. ${fmtBeside(aside, s.maxLogBytes, true)} of them are damaged files set aside (.seg.corrupt in the ` +
        'data directory), which are never removed for the limit — delete them by hand or raise the limit.';
    return u.onlyLastDay
      ? `The limit cannot be kept: the last 24 hours of logs alone take ${fmtBeside(u.leftLogBytes, s.maxLogBytes, true)}, more than the ` +
        `${fmtRoundSize(s.maxLogBytes)} limit. Events newer than a day are never removed for the limit — raise the limit or send fewer events.`
      : `The limit cannot be kept: the log files that hold the last 24 hours take ${fmtBeside(u.leftLogBytes, s.maxLogBytes, true)}, more than the ` +
        `${fmtRoundSize(s.maxLogBytes)} limit. A file with an event newer than a day is never removed for the limit — raise the limit or send fewer events.`;
  });

  readonly confirmTitle = computed(() => {
    const files = this.confirming()?.plan.files ?? 0;
    return files === 1 ? 'Remove 1 log file?' : `Remove ${fmtCount(files)} log files?`;
  });

  readonly confirmText = computed(() => {
    const plan = this.confirming()?.plan;
    if (!plan) return '';
    const size = whole(fmtRoundSize(plan.bytes));
    const upTo = plan.newestAt ? fmtPoint(new Date(plan.newestAt), new Date()) : '';
    return plan.files === 1
      ? `With this limit the oldest log file is removed within a minute: 1 file, ${size}, with events up to ${upTo}. It cannot be restored.`
      : `With this limit the oldest log files are removed within a minute: ${fmtCount(plan.files)} files, ${size}, with events up to ${upTo}. They cannot be restored.`;
  });

  /** With every file older than a day gone the limit is passed still: said before anything is saved. */
  readonly confirmStill = computed(() => {
    const asked = this.confirming();
    const left = asked?.plan.unkept;
    if (!asked || !left) return null;
    const { maxLogBytes, minFreeBytes } = asked.limit;
    return left.size
      ? `The limit will still not be kept: ${whole(fmtBeside(left.leftLogBytes, maxLogBytes, true))} of log files are left, and they are never removed for it.`
      : `The free space will still not be kept: the disk will have ${whole(fmtBeside(left.freeBytes, minFreeBytes, true))} free, ` +
        `less than the ${whole(fmtRoundSize(minFreeBytes))} to keep.`;
  });

  ngOnInit(): void {
    this.api.getStorageLimit().subscribe({
      next: s => this.take(s),
      error: () => this.loadFailed.set(true),
    });
    const timer = setInterval(() => this.refresh(), STORAGE_LIMIT_REFRESH_MS);
    this.destroyRef.onDestroy(() => clearInterval(timer));
  }

  /**
   * Asks again for what the disk holds and what the limit has done. Edits in the form stay as they
   * are; with none, the form follows what is saved — by somebody else, too.
   */
  refresh(): void {
    if (this.saving()) return;
    const saves = this.saves;
    this.api.getStorageLimit().subscribe({
      next: s => {
        if (saves !== this.saves) return;   // asked before a save: the save's own answer is newer
        this.loadFailed.set(false);
        if (this.dirty()) this.status.set(s);
        else this.take(s);
      },
      error: () => { /* what is on the card stays: the next minute asks again */ },
    });
  }

  /** A size input's value: a number, or nothing. */
  size(value: unknown): number | null {
    return typeof value === 'number' && Number.isFinite(value) ? value : null;
  }

  save(): void {
    const s = this.status();
    // One question at a time: a press while the server is asked or the window is up asks nothing.
    if (!s || this.saving() || this.confirming()) return;
    const enabled = this.enabled();
    const maxLogBytes = toBytes(this.maxGb());
    const minFreeBytes = toBytes(this.minFreeGb());
    // Said here in the page's own units; the server refuses the same, in bytes.
    if (enabled && maxLogBytes <= 0) {
      this.saveError.set('Set the size to keep the log files under.');
      return;
    }
    if (enabled && s.disk.totalBytes > 0 && minFreeBytes >= s.disk.totalBytes) {
      this.saveError.set(`The free space to keep must be less than the disk, ${fmtRoundSize(s.disk.totalBytes)}.`);
      return;
    }

    const limit: StorageLimitRequest = { enabled, maxLogBytes, minFreeBytes };
    this.saveError.set(null);
    // A limit that is off removes nothing, and is saved as it always was. One that is on is asked
    // about first — against the limit the server has in force, whoever saved that one.
    if (!enabled) {
      this.put(limit);
      return;
    }
    this.saving.set(true);
    // An answer that comes after the card has gone saves nothing: the page was left with the save unasked.
    this.api.planStorageLimit(limit).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: plan => {
        if (plan.files > plan.savedFiles) {
          this.saving.set(false);
          this.shownAt = this.clock();
          this.confirming.set({ limit, plan });
        } else {
          this.put(limit);
        }
      },
      // Not counted, not saved: a limit is never saved without the question it may need. A limit
      // the save would refuse (400) is refused in the save's own words; a count that could not be
      // made, whatever the server says of it, has the card's one sentence.
      error: e => this.failed(e?.status === 400 ? e : null),
    });
  }

  /** The window's red button: the limit is saved as it was asked about. */
  confirmSave(): void {
    const asked = this.confirming();
    if (asked && !this.saving() && this.settled()) this.put(asked.limit);
  }

  /** Cancel, the cross, Escape, the backdrop: nothing is saved, and the form stays as it was typed. */
  cancelConfirm(): void {
    if (!this.saving() && this.settled()) this.confirming.set(null);
  }

  /**
   * Whether the window has been up long enough to take a press. A press before that was aimed at
   * the page under it: on the red button it would remove log files unread, and on the backdrop it
   * would put the question away before it was seen.
   */
  private settled(): boolean {
    return this.clock() - this.shownAt >= STORAGE_LIMIT_CONFIRM_SETTLE_MS;
  }

  private put(limit: StorageLimitRequest): void {
    this.saves++;
    this.saving.set(true);
    this.api.putStorageLimit(limit).subscribe({
      next: saved => {
        this.take(saved);
        this.saving.set(false);
        this.confirming.set(null);
      },
      error: e => this.failed(e),
    });
  }

  /** A count or a save that failed: said beside Save, with the window — if it was up — put away. */
  private failed(e: { error?: { error?: string } } | null): void {
    this.saveError.set(e?.error?.error ?? 'Failed to save the storage limit.');
    this.saving.set(false);
    this.confirming.set(null);
  }

  private take(s: StorageLimitStatus): void {
    const form = { enabled: s.enabled, maxGb: toGb(s.maxLogBytes), minFreeGb: toGb(s.minFreeBytes) };
    this.status.set(s);
    this.enabled.set(form.enabled);
    this.maxGb.set(form.maxGb);
    this.minFreeGb.set(form.minFreeGb);
    this.saved.set(form);
  }
}
