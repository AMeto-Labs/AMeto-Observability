import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';
import { RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { LucideAngularModule } from 'lucide-angular';
import { format } from 'date-fns';

import { ModalComponent } from '../../../../../shared/components/ui';
import { FilterFieldComponent } from '../../../../../shared/components/filter-field/filter-field';
import { ApiService } from '../../../../../core/services/api.service';
import { SearchHistoryService } from '../../../../../core/services/search-history.service';
import { levelShort } from '../../../../../core/models/event.model';
import { LogDeletionPreview, LogDeletionPreviewRequest, LogDeletionRow } from '../../../../../core/models/log-deletion.model';
import { renderMessageRowHtml } from '../../../../../shared/utils/clef-renderer';
import { fmtBytes } from '../../../../../shared/utils/format';
import { endOfMinuteIso, fmtDateInput, fmtPoint, quickRangeStart } from '../../../../../shared/utils/time-range';

/** How often the history is read again while a deletion is writing files. */
export const HISTORY_POLL_MS = 3000;

/** A confirmation that got no answer to read: whether the deletion began is not known. */
export const NO_ANSWER = 'The server did not answer. The deletion may have begun: see the history below.';

/** The quick ranges of the card; `all` is everything stored. */
type Chip = '1d' | '3d' | '7d' | 'all';

const CHIPS: readonly { key: Chip; label: string }[] = [
  { key: '1d', label: '1d' },
  { key: '3d', label: '3d' },
  { key: '7d', label: '7d' },
  { key: 'all', label: 'All stored' },
];

/** A sample event as the card draws it. */
interface SampleRow {
  id: string;
  time: string;
  level: string;
  levelKey: string;
  service: string;
  html: SafeHtml;
}

/** A deletion as the history draws it. */
interface HistoryRow {
  id: number;
  when: string;
  who: string;
  filter: string;
  range: string;
  rangeTitle: string;
  events: string;
  state: LogDeletionRow['state'];
  stateText: string;
  stateTitle: string | null;
  filesTotal: number;
  /** The files that are done with: written again, or left as they are. */
  filesSettled: number;
  /** Their share of the files, 0…100. Only a running deletion draws it, and that one has files. */
  progress: number;
}

/** `1 482 906` — a count in full, grouped by a thin space. */
export function fmtCount(n: number): string {
  return Math.round(n).toString().replace(/\B(?=(\d{3})+(?!\d))/g, '\u202F');
}

const plural = (n: number, one: string, many: string) => (n === 1 ? `1 ${one}` : `${fmtCount(n)} ${many}`);

/** About how long the files take to write again, in words. */
export function fmtAbout(seconds: number): string {
  if (seconds < 60) return 'less than a minute';
  const minutes = Math.round(seconds / 60);
  if (minutes < 90) return minutes === 1 ? 'about 1 minute' : `about ${minutes} minutes`;
  return `about ${Math.round(minutes / 60)} hours`;
}

/**
 * A deletion's range as the history names it: `all stored`, `28 Nov`, `27–28 Nov`, `27 Nov – 2 Dec`;
 * with the year where an end is not in the current one.
 */
export function rangeLabel(row: Pick<LogDeletionRow, 'from' | 'to' | 'allStored'>, now = new Date()): string {
  if (row.allStored) return 'all stored';
  const from = new Date(row.from);
  const to = new Date(row.to);
  if (from.getFullYear() !== to.getFullYear()) return `${format(from, 'd MMM yyyy')} – ${format(to, 'd MMM yyyy')}`;
  // One year for both ends from here on.
  const tail = to.getFullYear() !== now.getFullYear() ? ` ${to.getFullYear()}` : '';
  if (from.getMonth() !== to.getMonth()) return `${format(from, 'd MMM')} – ${format(to, 'd MMM')}${tail}`;
  if (from.getDate() !== to.getDate()) return `${from.getDate()}–${format(to, 'd MMM')}${tail}`;
  return `${format(to, 'd MMM')}${tail}`;
}

/** A moment as a `datetime-local` input holds it, to the minute, in the browser's zone. */
const toInput = (d: Date) => format(d, "yyyy-MM-dd'T'HH:mm");

/**
 * Settings → Retention, the card "Delete events" (design canvas, page `logs-next`: boards
 * "LogsNext-delete" and "LogsNext-storage-states"). An administrator writes a filter and a range,
 * previews what they match — the count, the files that hold it, a chart, the newest four — and
 * confirms by typing the count. From then on the events are in no answer; the History below says
 * how far the files have been written again.
 *
 * <p>The preview on the screen is the one the server holds: any edit of the filter or the range
 * takes it off the screen, and so does a confirmation the server refused as a conflict, so the
 * button that deletes never names something else than what is shown.</p>
 */
@Component({
  selector: 'app-delete-events-card',
  imports: [LucideAngularModule, RouterLink, ModalComponent, FilterFieldComponent],
  templateUrl: './delete-events-card.html',
  styleUrl: './delete-events-card.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DeleteEventsCardComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly sanitizer = inject(DomSanitizer);
  private readonly logsHistory = inject(SearchHistoryService).forScope('logs');

  readonly chips = CHIPS;

  // ── The form ───────────────────────────────────────────────────────────────
  readonly filter = signal('');
  /** The two ends as their inputs hold them (`yyyy-MM-ddTHH:mm`); empty with everything stored. */
  readonly from = signal('');
  readonly to = signal('');
  readonly chip = signal<Chip | null>(null);
  readonly allStored = computed(() => this.chip() === 'all');

  /** The newest filter the Logs page ran for this user, if it has one. */
  readonly logsFilter = computed(() => this.logsHistory.recent()[0] ?? null);

  private readonly range = computed<{ from: Date; to: Date } | null>(() => {
    const from = new Date(this.from());
    const to = new Date(this.to());
    // An empty input is no date: `new Date('')` is as invalid as one half typed.
    return !isNaN(from.getTime()) && !isNaN(to.getTime()) ? { from, to } : null;
  });

  /** There is a filter and a range to ask the server about. */
  readonly ready = computed(() => this.filter().trim() !== '' && (this.allStored() || this.range() !== null));

  // ── The preview ────────────────────────────────────────────────────────────
  readonly previewing = signal(false);
  readonly preview = signal<LogDeletionPreview | null>(null);
  /** Why the last preview was refused, and which part of the form it names. */
  readonly error = signal<string | null>(null);
  /** `filter` or `range`; anything else the server may name marks no part of the form. */
  readonly errorField = signal<string | null>(null);
  private previewCall: Subscription | null = null;

  readonly headline = computed(() => {
    const n = this.preview()?.events ?? 0;
    return n === 0 ? 'No events match' : n === 1 ? '1 event matches' : `${fmtCount(n)} events match`;
  });

  readonly details = computed(() => {
    const p = this.preview();
    if (!p || !p.firstEvent || !p.lastEvent) return '';   // nothing matched: there is no first and no last
    const now = new Date();
    return `${plural(p.services, 'service', 'services')} · ` +
      `${fmtPoint(new Date(p.firstEvent), now)} – ${fmtPoint(new Date(p.lastEvent), now)} · ` +
      `${plural(p.files, 'file', 'files')} to rewrite, about ${fmtBytes(p.bytes)}`;
  });

  /** Each bar's height, in percent of the tallest; a bar with a match is never too low to see. */
  readonly bars = computed(() => {
    const counts = this.preview()?.counts ?? [];
    const max = Math.max(1, ...counts);
    return counts.map(c => (c === 0 ? 0 : Math.max(4, Math.round((c / max) * 100))));
  });

  readonly samples = computed<SampleRow[]>(() => (this.preview()?.samples ?? []).map(ev => ({
    id: ev.id,
    time: format(new Date(ev['@t']), 'd MMM HH:mm:ss'),
    level: levelShort(ev['@l']),
    levelKey: (ev['@l'] ?? 'information').toLowerCase(),
    service: ev['@service'] ?? '',
    html: this.sanitizer.bypassSecurityTrustHtml(renderMessageRowHtml(ev['@mt'], ev.props)),
  })));

  /** The Logs page on the same filter and range: the two ends, or the first and the last match. */
  readonly logsLink = computed(() => {
    const p = this.preview();
    if (!p || !p.firstEvent || !p.lastEvent) return null;
    const from = new Date(p.allStored ? p.firstEvent : p.from);
    const to = new Date(p.allStored ? p.lastEvent : p.to);
    return { filter: p.filter, preset: 'custom', from: fmtDateInput(from), to: fmtDateInput(to) };
  });

  readonly deleteLabel = computed(() => `Delete ${plural(this.preview()?.events ?? 0, 'event', 'events')}…`);

  // ── The confirmation ───────────────────────────────────────────────────────
  readonly confirming = signal(false);
  readonly typed = signal('');
  readonly deleting = signal(false);
  readonly confirmError = signal<string | null>(null);
  /** The preview a confirmation was refused for as one the server no longer keeps. */
  private gone: number | null = null;

  readonly confirmTitle = computed(() => `Delete ${plural(this.preview()?.events ?? 0, 'event', 'events')}?`);

  readonly confirmText = computed(() => {
    const p = this.preview();
    if (!p) return '';
    return `${p.events === 1 ? 'It disappears' : 'They disappear'} from search at once and cannot be restored. ` +
      `The disk space returns as ${p.files === 1 ? '1 file is' : `${fmtCount(p.files)} files are`} rewritten — ${fmtAbout(p.seconds)}.`;
  });

  /** What has to be typed: the count, digits only. */
  readonly confirmCount = computed(() => String(this.preview()?.events ?? ''));

  readonly typedRight = computed(() => this.typed().replace(/\s/g, '') === this.confirmCount());

  // ── The history ────────────────────────────────────────────────────────────
  private readonly deletions = signal<readonly LogDeletionRow[] | null>(null);
  readonly historyFailed = signal(false);
  /** Ticks while a deletion is writing files, and while the history has yet to be read. */
  private poll: ReturnType<typeof setInterval> | null = null;
  private historyCall: Subscription | null = null;
  private reading = false;
  /** A deletion began while a read was on its way: that read's answer may not know of it. */
  private readAgain = false;
  private closed = false;

  /** Nothing until the first answer. */
  readonly history = computed<HistoryRow[] | null>(() => {
    const rows = this.deletions();
    if (rows === null) return null;
    const now = new Date();
    return rows.map(r => ({
      id: r.id,
      when: format(new Date(r.at), 'd MMM yyyy HH:mm'),
      who: r.user,
      filter: r.filter,
      range: rangeLabel(r, now),
      rangeTitle: r.allStored
        ? 'Everything stored at the time'
        : `${format(new Date(r.from), 'd MMM yyyy HH:mm')} – ${format(new Date(r.to), 'd MMM yyyy HH:mm')}`,
      events: fmtCount(r.events),
      state: r.state,
      stateText: stateText(r),
      stateTitle: stateTitle(r),
      filesTotal: r.filesTotal,
      filesSettled: r.filesDone + r.filesLeft,
      progress: Math.round(((r.filesDone + r.filesLeft) / r.filesTotal) * 100),
    }));
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      // From here on no answer reads the history again or starts a timer. A confirmation on its
      // way is left to the server: it is not taken back by leaving the page.
      this.closed = true;
      this.previewCall?.unsubscribe();
      this.historyCall?.unsubscribe();
      if (this.poll !== null) clearInterval(this.poll);
    });
  }

  ngOnInit(): void {
    this.loadHistory();
    this.logsHistory.load();
  }

  // ── The form ───────────────────────────────────────────────────────────────
  setFilter(text: string): void {
    this.filter.set(text);
    this.edited();
  }

  useLogsFilter(): void {
    const filter = this.logsFilter();
    if (filter !== null) this.setFilter(filter);
  }

  setFrom(value: string): void {
    this.from.set(value);
    this.chip.set(null);
    this.edited();
  }

  setTo(value: string): void {
    this.to.set(value);
    this.chip.set(null);
    this.edited();
  }

  pick(chip: Chip): void {
    this.chip.set(chip);
    if (chip === 'all') {
      this.from.set('');
      this.to.set('');
    } else {
      const now = new Date();
      this.from.set(toInput(quickRangeStart(chip, now)));
      this.to.set(toInput(now));
    }
    this.edited();
  }

  /** The form is no longer what was previewed: the preview, and a count on its way, leave the screen. */
  private edited(): void {
    this.previewCall?.unsubscribe();
    this.previewCall = null;
    this.previewing.set(false);
    this.preview.set(null);
    this.error.set(null);
    this.errorField.set(null);
  }

  // ── The preview ────────────────────────────────────────────────────────────
  runPreview(): void {
    if (!this.ready() || this.previewing()) return;
    const range = this.range();
    // Everything stored is asked for by its chip and by nothing else; without it, being ready is having two ends.
    const request: LogDeletionPreviewRequest = this.allStored()
      ? { filter: this.filter().trim(), allStored: true }
      // A To bound is a minute, and the whole minute is in the range, as on the Logs page.
      : { filter: this.filter().trim(), from: range!.from.toISOString(), to: endOfMinuteIso(range!.to) };

    this.edited();
    this.previewing.set(true);
    this.previewCall = this.api.previewLogDeletion(request).subscribe({
      next: p => {
        this.preview.set(p);
        this.previewing.set(false);
      },
      error: e => {
        this.error.set(e?.error?.error ?? 'The preview failed.');
        this.errorField.set(e?.error?.field ?? null);
        this.previewing.set(false);
      },
    });
  }

  // ── The confirmation ───────────────────────────────────────────────────────
  openConfirm(): void {
    this.typed.set('');
    this.confirmError.set(null);
    this.confirming.set(true);
  }

  closeConfirm(): void {
    if (this.deleting()) return;
    this.confirming.set(false);
    // The server keeps this preview no more: it leaves the screen with the dialog that said so.
    if (this.preview()?.preview === this.gone) this.preview.set(null);
  }

  confirm(): void {
    const p = this.preview();
    if (!p || !this.typedRight() || this.deleting()) return;
    this.deleting.set(true);
    this.confirmError.set(null);
    this.api.confirmLogDeletion(p.preview, p.events).subscribe({
      next: row => {
        if (this.closed) return;
        this.deleting.set(false);
        this.confirming.set(false);
        this.preview.set(null);   // it is a deletion now, and the History's
        // The answer is the deletion's own row: it is shown and asked about from now on, whatever
        // the read of the whole list does.
        this.deletions.update(rows => [row, ...(rows ?? []).filter(r => r.id !== row.id)]);
        this.historyFailed.set(false);
        this.loadHistory(true);   // and what it finds decides whether to go on asking
      },
      error: e => {
        if (this.closed) return;
        this.deleting.set(false);
        const refusal = e?.error?.error;
        if (typeof refusal === 'string') {
          this.confirmError.set(refusal);
          if (e.status === 409) this.gone = p.preview;
        } else {
          // Nothing to read: the request may have reached the server all the same. The history says.
          this.confirmError.set(NO_ANSWER);
          this.loadHistory(true);
        }
      },
    });
  }

  // ── The history ────────────────────────────────────────────────────────────
  /**
   * Reads the history, one read at a time: a tick that finds a read on its way is passed over.
   * Asked again is for a deletion that may have just begun — the read on its way may have been
   * answered before it did, so the history is read once more when that answer has come.
   */
  private loadHistory(again = false): void {
    if (this.reading) {
      this.readAgain ||= again;
      return;
    }
    this.reading = true;
    this.historyCall = this.api.getLogDeletions().subscribe({
      next: answer => {
        this.deletions.set(answer.deletions);
        this.historyFailed.set(false);
        this.afterRead();
      },
      error: () => {
        // A list already shown stays. With none the card says so — and asks again at the next tick.
        if (this.deletions() === null) this.historyFailed.set(true);
        this.afterRead();
      },
    });
  }

  private afterRead(): void {
    this.reading = false;
    this.pollWhileNeeded();
    if (!this.readAgain) return;
    this.readAgain = false;
    this.loadHistory();
  }

  private pollWhileNeeded(): void {
    const needed = this.historyFailed() || !!this.deletions()?.some(r => r.state === 'running');
    if (needed && this.poll === null) {
      this.poll = setInterval(() => this.loadHistory(), HISTORY_POLL_MS);
    } else if (!needed && this.poll !== null) {
      clearInterval(this.poll);
      this.poll = null;
    }
  }
}

function stateText(r: LogDeletionRow): string {
  switch (r.state) {
    case 'running':    return `Rewriting files ${fmtCount(r.filesDone)} of ${fmtCount(r.filesTotal)}`;
    case 'done':       return 'Done';
    case 'incomplete': return `Incomplete — ${plural(r.filesLeft, 'file', 'files')} not rewritten`;
    default:           return 'Stopped';
  }
}

function stateTitle(r: LogDeletionRow): string | null {
  switch (r.state) {
    case 'incomplete':
      return `The events are hidden from every answer, but ${r.filesLeft === 1 ? '1 file' : `${fmtCount(r.filesLeft)} files`} could not ` +
        'be rewritten: the events stay on the disk there until the files pass their term.';
    case 'stopped':
      return 'After a restart the server could not read this filter. The events in the files not yet rewritten are shown again.';
    default:
      return null;
  }
}
