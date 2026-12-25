import {
  ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked,
} from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

import { AggregationDto } from '../../../../core/models/event.model';
import { ApiService } from '../../../../core/services/api.service';
import { copyToClipboard } from '../../../../shared/utils/clipboard';
import { composeFilter } from '../../store/events-filter.util';
import {
  TOP_VALUES_DRAWER, TOP_VALUES_SHEET, TopValueRow, TopValuesTarget, topValueCondition, topValuesFooter,
  topValuesHint, topValuesQuery, topValuesScope, topValuesTable, topValuesView,
} from '../../store/events-top-values.util';

/** The page's range as a request sends it, read when the count is asked: a preset's ends move with the clock. */
export type TopValuesRange = () => { from: string; to?: string };

/**
 * "Top values" of a property (design canvas, page `logs-next`, boards "LogsNext-top-values" and
 * "LogsNext-groups-phone"): the most frequent values among the events of the page's filter and
 * range, each with its count, its share and a bar; then, muted, the values folded away and the
 * events that carry none.
 *
 * <p>It is the page's own aggregation — `select count(*) where <filter> group by <property>` —
 * asked once per property and filter; "Open as table" puts that query in the search box. In the
 * drawer it stands in place of the Overview, with `=` and `≠` on a row under the cursor, which add
 * the value to the filter; in the phone's sheet ({@link sheet}) the rows are taller and have no
 * such buttons, as the board draws them.</p>
 */
@Component({
  selector: 'app-events-top-values',
  imports: [LucideAngularModule],
  templateUrl: './events-top-values.html',
  styleUrl: './events-top-values.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.tv--sheet]': 'sheet()' },
})
export class EventsTopValuesComponent {
  private readonly api = inject(ApiService);

  readonly target = input.required<TopValuesTarget>();
  /** The page's applied filter: what is counted, and what `=` and `≠` add to. */
  readonly filter = input<string>('');
  readonly range = input.required<TopValuesRange>();
  /** The phone's bottom sheet in place of the drawer's view. */
  readonly sheet = input<boolean>(false);

  /** A filter or a query for the page to run. */
  readonly filterSelected = output<string>();
  /** "Overview" in the drawer, the cross in the sheet. */
  readonly back = output<void>();

  readonly state = signal<'loading' | 'done' | 'failed'>('loading');
  readonly error = signal('');
  private readonly answer = signal<AggregationDto | null>(null);
  /** Counted up by Retry: the same question asked again. */
  private readonly asked = signal(0);
  readonly copied = signal(false);
  private copiedTimer?: ReturnType<typeof setTimeout>;

  readonly view = computed(() => {
    const answer = this.answer();
    if (!answer) return null;
    const absent = this.target().path === '@service' ? 'no service' : 'no such property';
    return topValuesView(answer, this.sheet() ? TOP_VALUES_SHEET : TOP_VALUES_DRAWER, absent);
  });
  readonly scope = computed(() => { const v = this.view(); return v ? topValuesScope(v) : ''; });
  readonly footer = computed(() => { const v = this.view(); return v ? topValuesFooter(v) : ''; });
  readonly hint = computed(() => topValuesHint(this.target().path));

  constructor() {
    effect(onCleanup => {
      const query = topValuesQuery(this.filter(), this.target().path);
      this.asked();
      untracked(() => {
        this.answer.set(null);
        this.error.set('');
        if (query === null) {
          this.state.set('failed');
          this.error.set('A table has no events to count.');
          return;
        }
        this.state.set('loading');
        const { from, to } = this.range()();
        const sub = this.api.aggregate({ filter: query, from, to }).subscribe({
          next: answer => {
            this.answer.set(answer);
            this.state.set('done');
          },
          error: (err: { error?: { error?: string } }) => {
            // The server's own sentence where it sent one: a syntax error, a budget, a busy server.
            this.error.set(err?.error?.error?.trim() || 'The values could not be counted.');
            this.state.set('failed');
          },
        });
        onCleanup(() => sub.unsubscribe());
      });
    });
  }

  retry(): void {
    this.asked.update(n => n + 1);
  }

  /** `=`: the events of the filter that have this value. */
  only(row: TopValueRow): void {
    this.narrow(row, false);
  }

  /** `≠`: the events of the filter that do not. */
  exclude(row: TopValueRow): void {
    this.narrow(row, true);
  }

  private narrow(row: TopValueRow, exclude: boolean): void {
    if (row.value === null) return;
    this.filterSelected.emit(composeFilter(this.filter(), 'and', topValueCondition(this.target().path, row.value, exclude)));
  }

  /** The same count as the page's own table. */
  openTable(): void {
    const query = topValuesQuery(this.filter(), this.target().path);
    if (query !== null) this.filterSelected.emit(query);
  }

  async copyTable(): Promise<void> {
    const view = this.view();
    if (!view?.rows.length) return;
    await copyToClipboard(topValuesTable(this.target().label, view));
    this.copied.set(true);
    clearTimeout(this.copiedTimer);
    this.copiedTimer = setTimeout(() => this.copied.set(false), 1200);
  }
}
