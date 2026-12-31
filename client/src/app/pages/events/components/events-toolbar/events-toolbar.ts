import {
  Component, OnInit, signal, computed, inject, viewChild,
  ChangeDetectionStrategy,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { Router } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';

import { FilterFieldComponent } from '../../../../shared/components/filter-field/filter-field';
import { AuthService } from '../../../../core/services/auth.service';
import { SearchHistoryService } from '../../../../core/services/search-history.service';
import { ViewportService } from '../../../../core/services/viewport.service';
import { EventsStore } from '../../store/events.store';
import { EventsViewSwitchComponent } from '../events-view-switch/events-view-switch';
import { BUILTIN_SUGGESTIONS, LEVEL_ITEMS } from '../../store/events-filter.util';
import { fmtShort } from '../../store/events-volume.util';

/** The phone's suggestion strip holds this many chips; the rest is a letter away. */
const PHONE_SUGGEST_MAX = 12;
/** The suggestions while nothing shows them: one empty list, so the field's input does not change. */
const NO_SUGGESTIONS: readonly string[] = [];
/** The phone's recent-searches list under the field: pinned first, five rows in all. */
const PHONE_RECENT_MAX = 5;

/**
 * Top toolbar: the filter field (the shared {@link FilterFieldComponent} — highlighting and
 * Ctrl+Space suggestions), plus the Apply / Clear / Live / Alert / Signals actions. Reads and
 * writes the shared {@link EventsStore}.
 *
 * <p>On a phone (design canvas, "Логи на телефоне") the same component renders the page's top
 * instead: a 48px header — "Logs", the range button that opens the filter sheet, the Live
 * switch, the Signals bell — then the search row with the same field and a "Filters · N"
 * button, then the strip of level chips that the filter bar shows wider. While the field has
 * focus the strip gives way to suggestion chips, and the recent searches open under them.</p>
 */
@Component({
  selector: 'app-events-toolbar',
  imports: [LucideAngularModule, NgTemplateOutlet, FilterFieldComponent, EventsViewSwitchComponent],
  templateUrl: './events-toolbar.html',
  styleUrls: ['./events-toolbar.scss', './events-toolbar.responsive.scss'],
  host: { style: 'display: contents' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsToolbarComponent implements OnInit {
  readonly store = inject(EventsStore);
  readonly viewport = inject(ViewportService);
  private readonly router = inject(Router);
  readonly history = inject(SearchHistoryService).forScope('logs');
  /** Rules are an admin's to write; the Alert button is shown to those who can save one. */
  readonly canCreateAlert = inject(AuthService).isAdmin;

  private readonly field = viewChild(FilterFieldComponent);

  readonly phone = this.viewport.phone;
  readonly levelItems = LEVEL_ITEMS;

  /**
   * What the field suggests: the language's words, then the properties the store has seen — read
   * only while the popup or the phone's strip is open. The properties are walked out of every
   * event loaded, and read always, they would be walked again at every frame of a live tail and
   * every page of a search, with the toolbar drawn again each time, for a list nobody had open.
   */
  readonly suggestions = computed<readonly string[]>(() =>
    this.field()?.open() ? [...BUILTIN_SUGGESTIONS, ...this.store.knownPropPaths()] : NO_SUGGESTIONS);

  /** The phone's strip: the field's candidates for the identifier being typed, as many as a strip can take. */
  readonly phoneSuggestItems = computed(() => (this.field()?.matches() ?? []).slice(0, PHONE_SUGGEST_MAX));
  /** The strip's highlighted chip — the field's highlighted candidate. */
  readonly suggestIndex = computed(() => this.field()?.index() ?? 0);

  /** The phone's field has focus: the suggestion strip and the recent searches are out. */
  readonly phoneFocused = signal(false);

  /** The phone's range button: the preset's short name, or Custom (the Traces header's rule). */
  readonly phoneRangeLabel = computed(() => {
    const p = this.store.timePreset();
    return p === 'custom' ? 'Custom' : p;
  });

  /** The recent searches under the phone's field: pinned first, then recent, five in all. */
  readonly phoneRecent = computed(() => {
    const pinned = this.history.pinned().map(q => ({ q, pinned: true }));
    const recent = this.history.recent().map(q => ({ q, pinned: false }));
    return [...pinned, ...recent].slice(0, PHONE_RECENT_MAX);
  });

  readonly phoneRecentSummary = computed(() => {
    const p = this.history.pinned().length;
    const r = this.history.recent().length;
    return `${p} pinned · ${r} recent`;
  });

  /** Enter in the field: the search runs (on a phone the field has put the keyboard down). */
  onSubmit(): void {
    this.store.search();
  }

  ngOnInit(): void {
    this.history.load();
  }

  onFocusChange(focused: boolean): void {
    if (!focused) { this.phoneFocused.set(false); return; }
    if (!this.phone()) return;
    this.phoneFocused.set(true);
  }

  selectSuggestion(item: string): void {
    this.field()?.applySuggestion(item);
  }

  /** The phone's keyword chips and the ↵ chip: text at the caret, the field kept in focus. */
  insertText(text: string): void {
    this.field()?.insertText(text);
  }

  /**
   * A rule from what the list shows: the editor opens with the APPLIED filter — the level and
   * service pickers write their clauses into it, so what the list shows is what the rule counts —
   * or, for a table, its select, which the server takes apart into filter, measure and group-by.
   */
  createAlert(): void {
    void this.router.navigate(['/signals/rules/new'], { queryParams: { from: 'logs', q: this.store.filter() } });
  }

  /** A recent search tapped on the phone: it runs, and the keyboard goes. */
  applyRecent(query: string): void {
    this.store.applyFilter(query);
    this.field()?.blur();
  }

  pinRecent(query: string, pinned: boolean, e: Event): void {
    e.stopPropagation();
    this.history.setPinned(query, pinned);
  }

  removeRecent(query: string, e: Event): void {
    e.stopPropagation();
    this.history.remove(query);
  }

  /** The phone field's × : the same as the toolbar's Clear filter. */
  /** A look-around sets the applied filter aside: the field shows it greyed, with `off`. */
  readonly filterOff = computed(() => this.store.around() !== null && this.store.filter() !== '');

  clearFilter(): void {
    this.store.applyFilter('');
  }

  /** A count on a chip: `412`, `12.4K`, `2.0M` — a range holds more than a page does. */
  readonly fmtCount = fmtShort;

  /** The typed expression is not the one the list was asked with. */
  readonly unapplied = computed(() => !this.filterOff() && this.store.filterInput().trim() !== this.store.filter().trim());

  /** Half the levels or fewer are on: the ones that are, are what the reader picked. */
  readonly fewLevels = computed(() => this.store.activeLevels().size * 2 <= this.levelItems.length);

  isLevelActive(level: string): boolean {
    return this.store.activeLevels().has(level);
  }
}
