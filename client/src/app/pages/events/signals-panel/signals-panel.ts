import {
  Component, input, output, signal, inject, OnInit,
  ChangeDetectionStrategy, ChangeDetectorRef,
} from '@angular/core';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';
import { LucideAngularModule } from 'lucide-angular';
import { forkJoin } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { SearchHistoryComponent } from '../../../shared/components/search-history/search-history';
import { AlertSeverity } from '../../../core/models/alert.model';
import { levelShort } from '../../../core/models/event.model';
import { renderTemplateHtml } from '../../../shared/utils/clef-renderer';
import { findLikeFilter } from '../store/events-filter.util';
import { fmtSeen } from '../store/events-groups.util';
import { fmtFull } from '../store/events-volume.util';

/** The new messages the panel lists; "See all" shows the rest. */
const NEW_MESSAGES_SHOWN = 5;
const DAY_MS = 86_400_000;

/** A message template the server first saw in the last 24 hours. */
interface NewMessage {
  template: string;
  html: SafeHtml;
  level: string;
  levelShort: string;
  /** `first seen 11:14 · 214 events` */
  meta: string;
  /** False for a template the answer cut short: it cannot be named in a filter. */
  canApply: boolean;
}

interface FiringAlert {
  id: string;
  name: string;
  severity: AlertSeverity;
  filter?: string;
}

/**
 * Right-hand quick-access panel on the events page:
 *   1. Log-source alert rules that are currently **firing** (top).
 *   2. **New messages · 24 h**: the message templates the server first saw in the last day
 *      (design canvas, page `logs-next`, board "LogsNext-groups-new").
 *   3. The user's **search history** — pinned first, then recent.
 * Clicking any entry applies its filter to the events query.
 */
@Component({
  selector: 'app-signals-panel',
  imports: [LucideAngularModule, SearchHistoryComponent],
  templateUrl: './signals-panel.html',
  styleUrl: './signals-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SignalsPanelComponent implements OnInit {
  private api = inject(ApiService);
  private cdr = inject(ChangeDetectorRef);
  private sanitizer = inject(DomSanitizer);

  /** Current filter — kept for wiring compatibility with the events page. */
  readonly currentFilter = input<string>('');
  readonly filterSelected = output<string>();
  readonly closed = output<void>();
  /** A new message was picked: the filter that lists its events. */
  readonly messageSelected = output<string>();
  /** "See all": the Groups view of the last day, new messages only. */
  readonly newMessagesRequested = output<void>();

  readonly firing = signal<FiringAlert[]>([]);
  readonly newMessages = signal<NewMessage[]>([]);
  /** How many there are, of which {@link newMessages} are the largest. */
  readonly newMessageCount = signal(0);

  ngOnInit(): void {
    this.loadFiring();
    this.loadNewMessages();
  }

  /** The templates first seen in the last 24 hours, whatever the page's filter is. */
  private loadNewMessages(): void {
    const now = Date.now();
    this.api.getEventGroups({
      from: new Date(now - DAY_MS).toISOString(), to: new Date(now).toISOString(),
      newOnly: true, limit: NEW_MESSAGES_SHOWN,
    }).subscribe({
      next: groups => {
        this.newMessageCount.set(groups.groups);
        this.newMessages.set(groups.rows.map(row => ({
          template: row.template,
          html: this.sanitizer.bypassSecurityTrustHtml(renderTemplateHtml(row.template)),
          level: row.level.toLowerCase(),
          levelShort: levelShort(row.level),
          meta: `first seen ${fmtSeen(row.firstSeen).time} · ${fmtFull(row.count)} ${row.count === 1 ? 'event' : 'events'}`,
          canApply: !row.templateCut,
        })));
        this.cdr.markForCheck();
      },
      // No block is the answer to a count that failed: the panel's other two do not depend on it.
      error: () => this.cdr.markForCheck(),
    });
  }

  applyNewMessage(message: NewMessage): void {
    if (message.canApply) this.messageSelected.emit(findLikeFilter(message.template));
  }

  /** Log-source rules whose live state is Firing. */
  private loadFiring(): void {
    forkJoin({ rules: this.api.getAlerts(), states: this.api.getAlertState() }).subscribe({
      next: ({ rules, states }) => {
        const firingIds = new Set(states.filter(s => s.state === 'Firing').map(s => s.ruleId));
        this.firing.set(
          rules
            .filter(r => r.source === 'Log' && firingIds.has(r.id))
            .map(r => ({ id: r.id, name: r.name, severity: r.severity, filter: r.filter })),
        );
        this.cdr.markForCheck();
      },
      error: () => this.cdr.markForCheck(),
    });
  }

  apply(filter: string | undefined): void {
    if (filter) this.filterSelected.emit(filter);
  }
}
