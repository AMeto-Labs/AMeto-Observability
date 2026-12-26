import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, signal, untracked,
} from '@angular/core';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';
import { Router } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { Subscription } from 'rxjs';

import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { ViewportService } from '../../../../core/services/viewport.service';
import { EventDto } from '../../../../core/models/event.model';
import { EmptyStateComponent } from '../../../../shared/components/ui';
import { renderMessageRowHtml, renderTemplateHtml } from '../../../../shared/utils/clef-renderer';
import { copyToClipboard } from '../../../../shared/utils/clipboard';
import { EventsStore } from '../../store/events.store';
import { composeFilter, excludeLikeFilter, findLikeFilter } from '../../store/events-filter.util';
import { GroupRow, groupRows, groupsFooter, moreLine, newOnlyLine } from '../../store/events-groups.util';
import { fmtFull } from '../../store/events-volume.util';
import { fmtPoint } from '../../../../shared/utils/time-range';

/** The events an open row shows. */
const LATEST = 3;

/** One of an open row's latest events, as it is drawn. */
interface LatestRow {
  id: string;
  at: string;
  service: string;
  html: SafeHtml;
}

/**
 * The Groups view of the logs page: the message templates of the applied filter and range, by
 * count (design canvas, page `logs-next`: boards "LogsNext-groups", "LogsNext-groups-new" and
 * "LogsNext-groups-phone").
 *
 * A table — count, share, trend, level, services, first and last seen, the template with its
 * holes tinted — with "New only" in its header; a row opens to its latest three events and what
 * can be done with the group. On a phone, a card per template; a tap shows the group's events.
 *
 * The store owns the answer ({@link EventsStore.groups}); this component draws it, reads an open
 * row's events itself, and turns the buttons into the store's `showEvents`, `applyFilter` and
 * `setGroupsNewOnly`.
 */
@Component({
  selector: 'app-events-groups',
  imports: [LucideAngularModule, EmptyStateComponent, DatePipe],
  templateUrl: './events-groups.html',
  styleUrl: './events-groups.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsGroupsComponent {
  readonly store = inject(EventsStore);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly sanitizer = inject(DomSanitizer);
  private readonly viewport = inject(ViewportService);

  readonly phone = this.viewport.phone;
  /** Rules are an admin's to write, as on the toolbar's Alert button. */
  readonly canCreateAlert = inject(AuthService).isAdmin;

  readonly rows = computed<GroupRow[]>(() => {
    const dto = this.store.groups();
    return dto ? groupRows(dto) : [];
  });

  /** The templates as markup, by row: built once for an answer, not on every pass. */
  readonly templates = computed<SafeHtml[]>(() =>
    this.rows().map(row => this.sanitizer.bypassSecurityTrustHtml(renderTemplateHtml(row.group.template))));

  readonly more = computed(() => {
    const dto = this.store.groups();
    return dto ? moreLine(dto) : '';
  });

  readonly footer = computed(() => {
    const dto = this.store.groups();
    if (dto) return groupsFooter(dto, this.store.groupsNewOnly());
    return this.store.groupsState() === 'loading' ? 'Counting…' : '';
  });

  readonly newOnlyLine = computed(() => {
    const dto = this.store.groups();
    return dto && this.store.groupsNewOnly() ? newOnlyLine(dto) : '';
  });

  /** An answer that is not the whole range says how far back it reaches, and why. */
  readonly partial = computed(() => {
    const dto = this.store.groups();
    if (!dto?.partial) return '';
    const whole = dto.countedFrom <= Date.parse(dto.from);
    return whole ? dto.partial : `Counted back to ${fmtPoint(new Date(dto.countedFrom), new Date())} · ${dto.partial}`;
  });

  // ── The open row ─────────────────────────────────────────────────────────

  /** The open row's place in {@link rows}; -1 when none is open. */
  readonly open = signal(-1);
  readonly latest = signal<LatestRow[]>([]);
  readonly latestState = signal<'loading' | 'done' | 'failed'>('done');
  private latestSub: Subscription | undefined;

  readonly latestCaption = computed(() => {
    const row = this.rows()[this.open()];
    if (!row || this.latestState() !== 'done') return '';
    return `Latest ${this.latest().length} of ${fmtFull(row.group.count)}`;
  });

  constructor() {
    // Another answer: its rows are other rows, in another order.
    effect(() => {
      this.store.groups();
      untracked(() => this.close());
    });
    inject(DestroyRef).onDestroy(() => this.latestSub?.unsubscribe());
  }

  /** A template the answer cut short cannot be named in a filter, so its row does not open. */
  canOpen(row: GroupRow): boolean {
    return !row.group.templateCut;
  }

  toggle(index: number): void {
    const row = this.rows()[index];
    if (!row || !this.canOpen(row)) return;
    if (this.open() === index) { this.close(); return; }
    if (this.phone()) { this.showEvents(row); return; }

    this.open.set(index);
    this.loadLatest(row);
  }

  private close(): void {
    this.latestSub?.unsubscribe();
    this.latestSub = undefined;
    this.open.set(-1);
    this.latest.set([]);
    this.latestState.set('done');
  }

  /** The group's newest events, of the range the groups were counted over. */
  private loadLatest(row: GroupRow): void {
    const dto = this.store.groups();
    if (!dto) return;
    this.latestSub?.unsubscribe();
    this.latest.set([]);
    this.latestState.set('loading');

    const acc: EventDto[] = [];
    this.latestSub = this.api.streamEvents({
      filter: this.filterOf(row), from: dto.from, to: dto.to, count: LATEST, dir: 'backward',
    }).subscribe({
      next: ev => acc.push(ev),
      complete: () => { this.latest.set(acc.map(ev => this.latestRow(ev))); this.latestState.set('done'); },
      // What arrived before the failure is still the group's.
      error: () => { this.latest.set(acc.map(ev => this.latestRow(ev))); this.latestState.set(acc.length ? 'done' : 'failed'); },
    });
  }

  private latestRow(ev: EventDto): LatestRow {
    return {
      id: ev.id,
      at: ev['@t'],
      service: ev['@service'] ?? '',
      html: this.sanitizer.bypassSecurityTrustHtml(renderMessageRowHtml(ev['@mt'], ev.props)),
    };
  }

  // ── What can be done with a group ────────────────────────────────────────

  /** The applied filter narrowed to the row's template. */
  private filterOf(row: GroupRow): string {
    return composeFilter(this.store.filter(), 'and', findLikeFilter(row.group.template));
  }

  showEvents(row: GroupRow): void {
    this.store.showEvents(this.filterOf(row));
  }

  exclude(row: GroupRow): void {
    this.store.applyFilter(excludeLikeFilter(row.group.template, this.store.filter()));
  }

  createAlert(row: GroupRow): void {
    void this.router.navigate(['/signals/rules/new'], { queryParams: { from: 'logs', q: this.filterOf(row) } });
  }

  copyTemplate(row: GroupRow): void {
    void copyToClipboard(row.group.template);
  }
}
