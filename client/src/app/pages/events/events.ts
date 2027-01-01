import {
  Component, inject, viewChild, viewChildren, ElementRef, OnInit, HostListener,
  ChangeDetectionStrategy, afterRenderEffect, effect, untracked, signal, computed, DestroyRef,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import {
  NavigationCancel, NavigationEnd, NavigationError, NavigationSkipped, NavigationStart, Router,
} from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import {
  injectVirtualizer, measureElement as measureRenderedElement,
} from '@tanstack/angular-virtual';

import { EmptyStateComponent } from '../../shared/components/ui';
import { BottomSheetComponent } from '../../shared/components/bottom-sheet/bottom-sheet';
import { EventDto, AggregationDto } from '../../core/models/event.model';
import { ViewportService } from '../../core/services/viewport.service';
import { ApiService, ExportFormat } from '../../core/services/api.service';
import { downloadBlob } from '../../shared/utils/download';
import { EventsToolbarComponent } from './components/events-toolbar/events-toolbar';
import { EventsFilterBarComponent } from './components/events-filter-bar/events-filter-bar';
import { EventsVolumeStripComponent } from './components/events-volume-strip/events-volume-strip';
import { EventsAroundBannerComponent } from './components/events-around-banner/events-around-banner';
import { EventsFilterSheetComponent } from './components/events-filter-sheet/events-filter-sheet';
import { EventColumnsComponent } from './components/event-columns/event-columns';
import { clampWidth, columnLayout, STANDARD_LAYOUT } from './store/event-columns';
import { EventListRowComponent } from './components/event-list-row/event-list-row';
import { EventDetailComponent } from './components/event-detail/event-detail';
import { MessageActionSheetComponent } from './components/message-action-sheet/message-action-sheet';
import { AggregationTableComponent, aggRowSummary } from './components/aggregation-table/aggregation-table';
import { EventsGroupsComponent } from './components/events-groups/events-groups';
import { SignalsPanelComponent } from './signals-panel/signals-panel';
import { AROUND_PAGE, EXPORT_MAX, EventsStore } from './store/events.store';
import { fmtFull, fmtShort } from './store/events-volume.util';
import { UserPreferencesService } from '../../core/services/user-preferences.service';

/** The SERVICE cell around its name: the 10px right padding. */
const SVC_COL_CHROME = 10;
/** The SERVICE column is never wider than this — a longer name ends in an ellipsis… */
const SVC_COL_MAX = 140;
/** …and never narrower than its header. */
const SVC_COL_MIN = 60;
/** The tablet's SERVICE column (design canvas, "Планшет 768 — логи"): one width, not measured. */
const SVC_COL_TABLET = 120;
/** The tablet's drawer: a 440px slide-over, whatever width the desktop drawer was dragged to. */
const DRAWER_TABLET = 440;

/**
 * A day separator in the list: the date has left the row, so a line names the day before the
 * first row of each new date. On a phone (design canvas, "Анатомия строки на телефоне") also
 * before the first row of the list when that is not today; the table says that day in its header
 * instead ({@link EventsComponent.topDay}). An item of the virtual list in its own right, so it
 * scrolls with the rows and is counted in their indices.
 */
export interface DaySeparator {
  kind: 'day';
  /** `yyyy-MM-dd`, local time, as the rows' times are local. */
  date: string;
  /** The virtualizer's key: `day:` + the date, which no event id can be, and one of a kind. */
  id: string;
}

/** One entry of the virtual list: an event, or a day separator. */
export type ListItem = EventDto | DaySeparator;

/** A collapsed row of the table: --log-row-h (_theme.scss, event-list-row.scss); the two move together. */
export const ROW_H = 19;
/** The same on a touch screen: --log-row-h-touch. */
export const ROW_H_TOUCH = 24;
/** A wrapped row of one line, which most are: ROW_H + 2 + 3 of padding and the 1px rule. Measured after. */
const WRAPPED_ROW_ESTIMATE = ROW_H + 6;
/** The phone's two-line rows are estimated at this height and measured (design: 49 / 67px). */
export const PHONE_ROW_ESTIMATE = 60;
/** The phone's day separator: fixed by its stylesheet, so this is exact rather than a guess. The
 *  table's is a row like any other, and as high as one. */
export const DAY_SEPARATOR_H = 24;
/** A separator's virtualizer key begins with this; an event id never does. */
const DAY_KEY_PREFIX = 'day:';

export function isDaySeparator(item: ListItem | undefined): item is DaySeparator {
  return !!item && (item as DaySeparator).kind === 'day';
}

/**
 * The local calendar day of an instant, `yyyy-MM-dd`, as the separator writes it. By the date's
 * own getters rather than a formatter: the phone's list runs this for every row on every live
 * flush, and date-fns' `format` parses its pattern each time it is called.
 */
export function dayOf(at: Date | string): string {
  const d = typeof at === 'string' ? new Date(at) : at;
  const m = d.getMonth() + 1;
  const day = d.getDate();
  return `${d.getFullYear()}-${m < 10 ? '0' : ''}${m}-${day < 10 ? '0' : ''}${day}`;
}

/** The mark in `history.state` of the entry the phone's event layer pushes; `id` is the event's. */
const LAYER_STATE = 'event-detail';

/** The event a history entry's state asks the phone's layer to show, or null for any other entry. */
export function layerEventId(state: unknown): string | null {
  const s = state as { ameto?: unknown; id?: unknown } | null | undefined;
  return s?.ameto === LAYER_STATE && typeof s.id === 'string' ? s.id : null;
}

/** Puts the layer's mark back on the current entry after a rewrite of its state (the Router's) lost it. */
function stampLayerEntry(id: string | null): void {
  if (id === null || layerEventId(history.state) === id) return;
  history.replaceState({ ...history.state, ameto: LAYER_STATE, id }, '');
}

/**
 * The rows with a separator before the first of each new day, `named` being the day that needs
 * none at the head. On a phone that is today — today's rows need no heading, and a live tail at
 * the head would otherwise carry one that moves with every arrival; in the table it is the first
 * row's own, which the header names.
 */
export function withDaySeparators(rows: readonly EventDto[], named: string): ListItem[] {
  const items: ListItem[] = [];
  const seen = new Set<string>();
  let current = named;
  for (const ev of rows) {
    const day = dayOf(ev['@t']);
    if (day !== current) {
      // A tail around midnight can bring a straggler of the day before between two rows of the new
      // one: the day is then headed twice, and the second heading needs a key of its own.
      items.push({ kind: 'day', date: day, id: DAY_KEY_PREFIX + day + (seen.has(day) ? `:${ev.id}` : '') });
      seen.add(day);
      current = day;
    }
    items.push(ev);
  }
  return items;
}

/**
 * Events page shell. All state and logic live in {@link EventsStore} (provided
 * here so each mount is fresh); the toolbar, filter bar and detail drawer are
 * self-contained children. This container only lays them out and drives the
 * fixed-height virtual list.
 *
 * <p>Below 640px (design canvas, "Логи на телефоне") the toolbar and filter bar give way to the
 * phone header, search row and chip strip the toolbar component renders, the rows are two lines
 * each and measured, day separators replace the date, the detail is a layer over the list and
 * the filters, Signals and the row's actions are bottom sheets. From 640 to 899px the drawer and
 * Signals panel slide over the list behind a scrim.
 * The breakpoints are read here through {@link ViewportService} and in the stylesheets through
 * `_breakpoints.scss`; the two name the same numbers.</p>
 */
@Component({
  selector: 'app-events',
  imports: [
    LucideAngularModule, EmptyStateComponent, BottomSheetComponent,
    EventsToolbarComponent, EventsFilterBarComponent, EventsFilterSheetComponent, EventsVolumeStripComponent,
    EventsAroundBannerComponent,
    EventColumnsComponent, EventListRowComponent, EventDetailComponent, MessageActionSheetComponent, SignalsPanelComponent,
    AggregationTableComponent, EventsGroupsComponent,
  ],
  templateUrl: './events.html',
  // Two stylesheets: the component-style budget (angular.json) is checked per stylesheet, and
  // the phone and tablet layers are kept apart from the desktop rules, as traces.scss does.
  styleUrls: ['./events.scss', './events.responsive.scss'],
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [EventsStore],
})
export class EventsComponent implements OnInit {
  readonly store = inject(EventsStore);
  readonly prefs = inject(UserPreferencesService);
  readonly viewport = inject(ViewportService);
  private readonly api = inject(ApiService);

  readonly columns = computed(() => this.viewport.phone() ? STANDARD_LAYOUT : columnLayout(this.store.columns()));
  private readonly resizing = signal<{ id: string; pointer: number; start: number; original: number; width: number } | null>(null);
  /** The look-around's dots with no level badge to stand after: they have a place of their own before the columns. */
  readonly markAlone = computed(() => !!this.store.around()?.matches && !this.columns().level);
  readonly sizing = computed(() => {
    const styles: Record<string, string> = {};
    if (this.viewport.phone()) return { styles, min: null };
    const drag = this.resizing();
    const widths = this.store.columnWidths();
    const marked = !!this.store.around()?.matches;
    let total = 10 + (this.viewport.coarse() ? 28 : 21) + 8 + (this.markAlone() ? 12 : 0);
    const { ordered } = this.columns();
    ordered.forEach(({ id }, index) => {
      const width = drag?.id === id ? drag.width : widths[id];
      const minLevel = marked ? 50 : 38;
      // The final column shares its header with the actions and fills the remaining row.
      // Keep its saved width for when it moves back between other columns.
      if (index === ordered.length - 1) {
        styles['--ev-flex-' + index] = '1 1 0px';
        total += clampWidth(id, 0) + 58;
        return;
      }
      const px = id === 'level' ? Math.max(minLevel, width ?? 0) :
        width ?? (id === 'time' ? 88 : id === 'service' ? parseFloat(this.svcCol()) : id === 'message' ? 360 : 160);
      styles['--ev-flex-' + index] = '0 0 ' + px + 'px';
      total += px;
    });
    return { styles, min: total + 'px' };
  });

  beginColumnResize(e: PointerEvent, id: string, cell: HTMLElement): void {
    if (e.button !== 0 || !e.isPrimary) return;
    e.preventDefault();
    const original = cell.offsetWidth;
    (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
    this.resizing.set({ id, pointer: e.pointerId, start: e.clientX, original, width: original });
  }

  resizeColumn(e: PointerEvent, finish = false): void {
    const drag = this.resizing();
    if (!drag || drag.pointer !== e.pointerId) return;
    const width = clampWidth(drag.id, drag.original + e.clientX - drag.start);
    if (finish) {
      this.resizing.set(null);
      if (width !== drag.original) this.store.setColumnWidth(drag.id, width);
    } else if (width !== drag.width) {
      this.resizing.set({ ...drag, width });
    }
  }

  cancelColumnResize(e: PointerEvent): void {
    if (this.resizing()?.pointer === e.pointerId) this.resizing.set(null);
  }

  stepColumn(e: Event, id: string, cell: HTMLElement, delta: number): void {
    e.preventDefault();
    this.store.setColumnWidth(id, cell.offsetWidth + delta);
  }

  private readonly columnHeader = viewChild<ElementRef<HTMLElement>>('columnHeader');

  readonly exporting = signal(false);
  /** Why the last export failed, or what it lacks; null when there is nothing to say, or it was dismissed. */
  readonly exportError = signal<string | null>(null);

  private eventsScroll = viewChild<ElementRef<HTMLElement>>('eventsScroll');
  private drawerEl = viewChild<ElementRef<HTMLElement>>('drawerEl');

  private rowEls = viewChildren<ElementRef<HTMLElement>>('evRowEl');
  private readonly destroyRef = inject(DestroyRef);

  /**
   * A touch screen, or the phone layout on any screen: the rows answer a long press with the
   * message action sheet and the detail opens action sheets in place of its cursor-anchored
   * menus. The phone layout counts even under a mouse — at 390px a menu drawn at the cursor
   * runs off the screen as surely as it would under a finger.
   */
  readonly touch = computed(() => this.viewport.phone() || this.viewport.coarse());

  /**
   * Width of the SERVICE column, one for the header and every row: the widest service name in
   * the loaded list with its padding, between SVC_COL_MIN and SVC_COL_MAX. Sized per
   * row it was a different width on each, and the message after it started somewhere else on
   * every line; a fixed width wasted room when the names were short.
   */
  readonly svcColWidth = computed(() => {
    this.fontsReady();                       // widths measured in a fallback font are redone
    let widest = 0;
    for (const name of Object.keys(this.store.serviceCounts())) widest = Math.max(widest, this.textWidth(name));
    return Math.min(SVC_COL_MAX, Math.max(SVC_COL_MIN, Math.ceil(widest) + SVC_COL_CHROME));
  });

  /** What `--svc-col` is set to: the measured width, or the tablet's fixed 120px. */
  readonly svcCol = computed(() => `${this.viewport.tablet() ? SVC_COL_TABLET : this.svcColWidth()}px`);

  /**
   * The drawer's inline width: the dragged preference on a desktop; nothing on a tablet or a
   * phone, where the stylesheet sizes the slide-over (440px) and the layer (the screen).
   */
  readonly drawerWidth = computed(() =>
    this.viewport.phone() || this.viewport.tablet() ? null : this.prefs.drawerWidth());

  /** Measured service-name widths: each name is measured once, not on every live flush. */
  private readonly nameWidths = new Map<string, number>();
  private measureCtx?: CanvasRenderingContext2D | null;
  private readonly fontsReady = signal(false);

  /** Match the desktop .ev-svc-name font when sizing the service column. */
  private textWidth(name: string): number {
    let w = this.nameWidths.get(name);
    if (w !== undefined) return w;
    if (this.measureCtx === undefined) {
      this.measureCtx = document.createElement('canvas').getContext('2d');
      const root = getComputedStyle(document.documentElement);
      const family = root.getPropertyValue('--font-code').trim();
      // Read from the same token the row's name is set in, so a change to the scale cannot leave
      // the measured column and the rendered name at different sizes. No stylesheet (a test
      // host): the token's value.
      const size = root.getPropertyValue('--fs-xs').trim() || '11px';
      const weight = root.getPropertyValue('--fw-regular').trim() || '300';
      if (this.measureCtx) this.measureCtx.font = `${weight} ${size} ${family || 'monospace'}`;
    }
    // No canvas (a test host): a generous per-character guess rather than nothing.
    w = this.measureCtx ? this.measureCtx.measureText(name).width : name.length * 7;
    this.nameWidths.set(name, w);
    return w;
  }

  /**
   * True while the list is parked at the head. It gates the virtualizer's scroll anchor and it
   * is the same predicate the store's follow mode uses — the viewport is a component concern,
   * so it is read here and pushed down rather than duplicated.
   */
  private readonly atHead = signal(true);
  /** The last load of newer rows the list was re-placed for (store.prependAnchor's number). */
  private prependSeen = 0;
  /** The last look-around the list was centred for, and the last return it was put back for. */
  private centredSeen = 0;
  private returnSeen = 0;
  /** The last row when a page was asked for to fill the list, which had nothing to scroll. */
  private filledBelow: string | undefined;
  /** The row at the top of the list when a look-around began — where "Back to results" returns to. */
  private aroundTop: string | undefined;
  readonly aroundPage = AROUND_PAGE;

  /**
   * Both other live surfaces on this client gate on document.hidden. This tail was the one that
   * went on taking a server search slot every hundred milliseconds for a page nobody was
   * looking at — and the frame clock it publishes on does not run while hidden, so it would
   * simply accumulate and then dump on return.
   */
  private readonly onVisibility = (): void => {
    if (document.hidden) this.store.pauseLive(); else this.store.resumeLive();
  };

  /**
   * What the virtual list holds: the rows with their day separators. In the table a list of one
   * day, which nearly every list is, IS the store's array — no copy per live flush. Every row is
   * asked, not the two ends: a tail is in the order of arrival, and around midnight its ends can
   * be of one day with another between them. The template reads either kind of item through
   * {@link asEvent} / {@link asDay}.
   */
  readonly listItems = computed<readonly ListItem[]>(() => {
    const rows = this.store.displayedEvents();
    if (this.viewport.phone()) return withDaySeparators(rows, dayOf(new Date()));
    if (rows.length === 0) return rows;
    const first = dayOf(rows[0]['@t']);
    return rows.every(ev => dayOf(ev['@t']) === first) ? rows : withDaySeparators(rows, first);
  });

  /** Whether rows are measured rather than assumed: wrapped rows, and every phone row. */
  readonly measured = computed(() => this.store.wrapMessages() || this.viewport.phone());

  /**
   * One virtualizer for BOTH list modes.
   *
   * <p>Wrap mode used to opt out of virtualization entirely — it rendered every row, because
   * fixed-height virtualization cannot hold variable heights. That is true, and the conclusion
   * was the wrong one: it made the mode that produces the TALLEST rows the only one that put
   * all of them in the DOM at once, so a wrapped 5000-row answer was ~5000 rows of layout and
   * the page stopped responding. Measured rows are the answer to variable heights, and the
   * Traces list already does exactly this with the same library.</p>
   *
   * <p>Fixed mode keeps its height (--log-row-h) and measures nothing, which is what the original
   * comment here was protecting: its rows are one line by construction, and measuring them
   * re-introduced an overlap on selection. Only wrap mode measures — and the phone, whose
   * two-line rows are 49 or 67px by their message ({@link measured}). `measureElement` is
   * `undefined` (not a no-op function) otherwise so the library takes its own non-measuring
   * path rather than one that lies about a height.</p>
   */
  readonly virtualizer = injectVirtualizer(() => {
    // Snapshot the rows ONCE per options evaluation; the per-item closures below read the
    // snapshot rather than the signal. Two things depend on that, and both fail silently
    // otherwise:
    //  • getItemKey and estimateSize are called once per index inside the measurement rebuild,
    //    so reading a signal there costs two reactive-graph reads per row per pass;
    //  • more importantly, the library decides whether to capture a scroll anchor by comparing
    //    the NEW getItemKey(0) against the key the PREVIOUS options produced — and its
    //    measurement view computes keys LAZILY. A closure that reads the live signal answers
    //    with the NEW key for the OLD measurement, the edge keys compare equal, and, because
    //    `count` is pinned at the buffer cap once a tail is at steady state so nothing else in
    //    that comparison moves, the anchor below would never be captured at all.
    // The closures must still be minted FRESH on each evaluation: a hoisted, stable getItemKey
    // would leave the library's measurement memo permanently valid and it would serve stale
    // keys for ever.
    const items = this.listItems();
    const phone = this.viewport.phone();
    const measured = this.measured();
    // Fixed mode: the collapsed row's pinned height (event-list-row.scss). Wrapped rows are one
    // line more often than not, so the estimate only has to be close enough that the scrollbar
    // does not jump while the real heights arrive. The phone's rows are 49 or 67px by their
    // message, so 60 is the guess between the two; its separators are exactly 24, the table's
    // are as high as a row.
    const fixed = this.touch() ? ROW_H_TOUCH : ROW_H;
    const rowHeight = phone ? PHONE_ROW_ESTIMATE : this.store.wrapMessages() ? WRAPPED_ROW_ESTIMATE : fixed;
    const dayHeight = phone ? DAY_SEPARATOR_H : fixed;
    return {
      count: items.length,
      scrollElement: this.eventsScroll(),
      estimateSize: (i: number) => isDaySeparator(items[i]) ? dayHeight : rowHeight,
      overscan: 20,
      getItemKey: (i: number) => items[i]?.id ?? i,
      measureElement: measured ? measureRenderedElement : undefined,
      // Rows are absolutely positioned and moved by transform, so the browser's own scroll
      // anchoring has nothing to work with: a prepend shifts every cumulative `start` while
      // scrollTop is untouched, and the line under the reader's eye walks down the screen one
      // row per arrival. 'end' re-finds the row at the current offset by key after the option
      // change and rewrites both the internal offset and the real scrollTop.
      //
      // It must NOT be on at the head, where the anchor item IS index 0 — that would pin the
      // old top row and scroll the user away from the events they turned Live on to watch.
      anchorTo: this.atHead() ? 'start' : 'end',
    } as const;
  });

  /** The item under the list's top edge, or undefined while there is none. */
  private readonly topItem = computed<ListItem | undefined>(() => {
    const offset = this.virtualizer.scrollOffset() ?? 0;
    const top = this.virtualizer.getVirtualItems().find(v => v.end > offset);
    return top ? this.listItems()[top.index] : undefined;
  });

  /**
   * The phone's sticky day heading: the date of the row under the list's top edge, drawn over
   * the list while that row's own separator has scrolled away. Nothing at the head (the first
   * separator, when there is one, is in view there), nothing while a separator itself is the
   * topmost item, nothing for today — today's rows carry no separator either.
   */
  readonly stickyDay = computed<string | null>(() => {
    if (!this.viewport.phone() || (this.virtualizer.scrollOffset() ?? 0) <= 0) return null;
    const item = this.topItem();
    if (!item || isDaySeparator(item)) return null;
    const day = dayOf(item['@t']);
    return day === dayOf(new Date()) ? null : day;
  });

  /**
   * The day the TIME column's header names: that of the row under the list's top edge, so the
   * rows below it down to the next separator are of that day. Null for an empty list.
   */
  readonly topDay = computed<string | null>(() => {
    const item = this.topItem() ?? this.listItems()[0];
    if (!item) return null;
    return isDaySeparator(item) ? item.date : dayOf(item['@t']);
  });

  /**
   * The row last opened in the phone's layer, kept marked after the layer closes (design canvas,
   * "Анатомия строки на телефоне": the row stays selected after Back, the list where it was) —
   * the list is still the one the reader left, so the row they came from is worth finding
   * again. Dropped with the list, when a new search runs.
   */
  readonly lastViewedId = signal<string | null>(null);

  /** The mark the list draws from it: the phone's alone. Wider, the table marks the open row only. */
  readonly lastViewedMark = computed(() => this.viewport.phone() ? this.lastViewedId() : null);

  /** The event whose message action sheet is open (a long press on its row), or null. */
  readonly messageSheetEvent = signal<EventDto | null>(null);

  /** How many loaded events share the sheet's message template — the count its heading shows. */
  readonly messageSheetLikeCount = computed(() => {
    const ev = this.messageSheetEvent();
    if (!ev) return 0;
    const mt = ev['@mt'];
    let n = 0;
    for (const e of this.store.events()) if (e['@mt'] === mt) n++;
    return n;
  });

  /** The toolbar, whose phone field's focus and recent searches the body's overlay reads. */
  readonly toolbar = viewChild(EventsToolbarComponent);

  /**
   * The phone's event layer in the browser's history. Opening the layer pushes an entry of its
   * own, marked in `history.state` ({@link layerEventId}), so the system Back (and, on iOS, the
   * edge swipe) closes the layer instead of leaving the page; a close by any other way — the
   * arrow, the X, Escape, a filter picked inside it — pops the entry again. Landing on the entry
   * from elsewhere — Forward after a Back, Back from the page the bottom bar went to (the entry
   * outlives this component), F5 — brings the layer back while its event is in the list, so the
   * entry never becomes a Back that does nothing. True while the current entry is the layer's.
   */
  private layerEntry = false;
  /** Whether the layer was open at the last run of the effect that keeps {@link layerEntry}. */
  private layerWasOpen = false;

  /** The event the entry this component was created on asks for, answered by the first load. */
  private readonly restoreLayerId = signal<string | null>(null);

  /** Whether the Router's navigation in flight was started by the browser's Back or Forward. */
  private popNavigation = false;

  private readonly onPopState = (e: PopStateEvent): void => {
    const landedId = layerEventId(e.state);
    if (landedId !== null) {
      // Forward onto the layer's entry: the layer returns while its event is listed; otherwise
      // the entry stays a plain one.
      if (!this.layerEntry && this.viewport.phone() && this.store.events().some(ev => ev.id === landedId)) {
        this.layerEntry = true;
        this.store.selectEvent(landedId);
      }
      return;
    }
    // Back off the layer's entry closes the layer. A close of our own (the history.back() in the
    // constructor's effect) has dropped the flag already, so its popstate changes nothing.
    this.restoreLayerId.set(null);
    if (!this.layerEntry) return;
    this.layerEntry = false;
    this.store.selectEvent(null);
  };

  constructor() {
    // Names measured before the web font arrived were measured in its fallback: measure again.
    void document.fonts?.ready.then(() => {
      this.nameWidths.clear();
      this.fontsReady.set(true);
    });

    // Turning Live on means "show me the newest", so go to the head and say so in both places
    // that hold the fact — the anchor's `atHead` here and the store's follow mode, which has no
    // way to see a scroll position of its own.
    //
    // This fires only on the false → true edge, which is exactly a tail the USER started: a
    // mid-tail restart (a filter change) and a resume after the tab was hidden both leave
    // `live` true throughout, so neither yanks the scroll out from under a reader.
    effect(() => {
      if (!this.store.live()) return;
      untracked(() => {
        this.atHead.set(true);
        // Set the mode outright rather than letting the scroll below announce it: a list
        // shorter than the viewport is already at offset 0, so scrollToOffset fires no scroll
        // event, and the page would sit at the head holding arrivals behind a pill.
        this.store.setFollow(true);
        this.virtualizer.scrollToOffset(0, { behavior: 'auto' });
      });
    });
    // Releases row elements the virtualizer still holds by key but that have left the document.
    // Keyed on event id, those entries outlive the answer that produced them, so a page left
    // open across many searches would otherwise pin a detached node per event ever rendered.
    // Tracks the ROW ARRAY, not the rendered elements, so scrolling pays nothing.
    afterRenderEffect(() => {
      this.store.displayedEvents();
      this.virtualizer.measureElement(null);
    });
    // Hands each rendered measured row over to be measured and observed. afterRender, not
    // effect: a height means nothing until the element exists and is laid out. Idempotent per
    // node, and a no-op in fixed mode, where nothing is measured.
    afterRenderEffect(() => {
      if (!this.measured()) return;
      for (const el of this.rowEls()) this.virtualizer.measureElement(el.nativeElement);
    });
    // A page of rows that does not fill the list leaves nothing to scroll, and older rows are read
    // on a scroll (onEventsScroll): on a tall window fifty rows of 19px would be the end of the
    // log. So the next page is asked for here, until the list is full or there is no more. Not
    // under a tail's few rows — those are fewer than a page, and Stop leaves the list as it is.
    afterRenderEffect(() => {
      const { store } = this;
      const height = this.virtualizer.scrollRect()?.height ?? 0;
      const total = this.virtualizer.getTotalSize();
      const rows = store.events();
      if (store.loading()) { this.filledBelow = undefined; return; }
      if (store.live() || store.loadingMore() || !store.hasMore()) return;
      if (height <= 0 || total > height || rows.length < store.pageSize()) return;
      // Once below any one row: a page that brought nothing new must not be asked for again.
      const last = rows[rows.length - 1].id;
      if (last === this.filledBelow) return;
      this.filledBelow = last;
      untracked(() => store.loadMore());
    });
    // Every switch of wrap mode — and of the phone layout, whose rows are another height again —
    // starts the row heights over. The virtualizer keeps each MEASURED height by row key and
    // prefers it to the estimate whatever `measureElement` says, so turning wrap off left every
    // row that had been measured at its wrapped height: the one-line rows sat spread out down
    // the list with the gaps where their extra lines had been, and the list never came back to
    // its one-line height. The reader is kept on the row at the top of the view — found in the OLD layout,
    // before the heights go — rather than left at a pixel offset that now points somewhere else
    // entirely.
    effect(() => {
      this.store.wrapMessages();
      this.columns();
      this.store.columnWidths();
      this.viewport.phone();
      untracked(() => {
        const v = this.virtualizer;
        // By key, not index: the phone's list can hold a separator the table's does not, so an index
        // taken in one layout lands a few rows off in the other.
        const topKey = this.atHead() ? undefined : this.topRowKey();
        v.measure();
        if (topKey === undefined) return;
        const index = this.listItems().findIndex(item => item.id === topKey);
        if (index >= 0) v.scrollToIndex(index, { align: 'start', behavior: 'auto' });
      });
    });
    // Newer rows were put above the list's first one (store.loadNewer). Scrolled away from the
    // head, the virtualizer's own anchor keeps the reader's row where it was. AT the head there
    // is no such anchor — offset 0 stays offset 0 — and the reader would be thrown fifty rows
    // up, to the far end of what they asked for; the row that was first is brought to the
    // middle instead, the new rows directly above it. After render: the rows have to be the
    // virtualizer's before an index into them means anything.
    afterRenderEffect(() => {
      const anchor = this.store.prependAnchor();
      if (!anchor || anchor.seq === this.prependSeen) return;
      this.prependSeen = anchor.seq;
      if (!untracked(() => this.atHead())) return;
      const index = untracked(() => this.listItems()).findIndex(item => item.id === anchor.id);
      if (index <= 0) return;
      this.atHead.set(false);
      this.virtualizer.scrollToIndex(index, { align: 'center', behavior: 'auto' });
    });
    // A look-around has read its event's neighbours: the event is brought to the middle of the
    // list, the rows after it above and the rows before it below.
    afterRenderEffect(() => {
      const centre = this.store.centerOn();
      if (!centre || centre.seq === this.centredSeen) return;
      this.centredSeen = centre.seq;
      const index = untracked(() => this.listItems()).findIndex(item => item.id === centre.id);
      if (index < 0) return;
      this.atHead.set(index === 0);
      this.virtualizer.scrollToIndex(index, { align: 'center', behavior: 'auto' });
    });
    // "Back to results" put the list back: the reader goes back to the row they left it at.
    afterRenderEffect(() => {
      const returned = this.store.aroundReturn();
      if (returned === this.returnSeen) return;
      this.returnSeen = returned;
      const top = this.aroundTop;
      this.aroundTop = undefined;
      const index = top === undefined ? -1 : untracked(() => this.listItems()).findIndex(item => item.id === top);
      if (index <= 0) {
        this.atHead.set(true);
        this.virtualizer.scrollToOffset(0, { behavior: 'auto' });
        return;
      }
      this.atHead.set(false);
      this.virtualizer.scrollToIndex(index, { align: 'start', behavior: 'auto' });
    });
    // The row the phone's layer showed last stays marked; a new search starts the list over.
    effect(() => {
      const id = this.store.selectedId();
      if (id && this.viewport.phone()) untracked(() => this.lastViewedId.set(id));
    });
    effect(() => {
      if (this.store.loading()) untracked(() => this.lastViewedId.set(null));
    });
    // The phone's sheets belong to the phone layout: a turn into the tablet's width leaves the
    // drawer and the Signals panel in their own shapes, and the sheets gone.
    effect(() => {
      if (this.viewport.phone()) return;
      untracked(() => {
        if (this.store.filterSheetOpen()) this.store.closeFilterSheet();
        if (this.messageSheetEvent()) this.messageSheetEvent.set(null);
      });
    });
    // The layer's history entry (see layerEntry): pushed when the layer opens, popped when it
    // closes any way but Back. A turn into the tablet's width closes the "layer" as well — the
    // drawer stays, the entry goes — so Back there leaves the page, as the tablet's always has.
    effect(() => {
      const ev = this.viewport.phone() ? this.store.selectedEvent() : null;
      untracked(() => {
        if (ev && !this.layerEntry) {
          history.pushState({ ameto: LAYER_STATE, id: ev.id }, '');
          this.layerEntry = true;
        } else if (!ev && this.layerWasOpen && this.layerEntry) {
          // Closed any way but Back — Back has dropped the flag already (onPopState). Only a layer
          // that WAS open: created on the layer's entry, the page holds the entry with no layer
          // yet, until the first answer decides what becomes of it (restoreLayerId).
          this.layerEntry = false;
          history.back();
        }
        this.layerWasOpen = !!ev;
      });
    });
    // Created on the layer's entry (F5, or Back from the page the bottom bar went to): the first
    // answer brings the layer back when it holds the event, and otherwise drops the entry rather
    // than leave a Back that does nothing.
    effect(() => {
      const id = this.restoreLayerId();
      if (id === null || this.store.loading()) return;
      untracked(() => {
        this.restoreLayerId.set(null);
        if (this.store.events().some(ev => ev.id === id)) {
          this.store.selectEvent(id);
        } else {
          this.layerEntry = false;
          history.back();
        }
      });
    });
    // The Router follows Back and Forward to the entry's URL, which is the URL of the moment the
    // entry was made: a load that completed under the open layer rewrote the layer's entry, not
    // the one before it. The store reads the URL once, on init, so what is on screen does not
    // change; the address is rewritten to it instead, after the Router's own navigation. That
    // same rewrite by the Router (replaceUrl) drops the mark from the layer's entry: put back.
    inject(Router).events.pipe(takeUntilDestroyed()).subscribe(e => {
      if (e instanceof NavigationStart) {
        this.popNavigation = e.navigationTrigger === 'popstate';
      } else if (e instanceof NavigationEnd) {
        if (this.popNavigation) {
          this.popNavigation = false;
          this.store.syncUrl();
        } else if (this.layerEntry) {
          stampLayerEntry(this.store.selectedId());
        }
      } else if (e instanceof NavigationCancel || e instanceof NavigationError || e instanceof NavigationSkipped) {
        this.popNavigation = false;
      }
    });
  }

  ngOnInit(): void {
    this.store.initFromUrl();
    // Created on the layer's own entry (see layerEntry): the first answer decides what becomes of it.
    const layerId = this.viewport.phone() ? layerEventId(history.state) : null;
    if (layerId !== null) {
      this.layerEntry = true;
      this.restoreLayerId.set(layerId);
    }
    document.addEventListener('visibilitychange', this.onVisibility);
    window.addEventListener('popstate', this.onPopState);
    this.destroyRef.onDestroy(() => {
      document.removeEventListener('visibilitychange', this.onVisibility);
      window.removeEventListener('popstate', this.onPopState);
    });
  }

  /** The tablet's slide-overs close on Escape, as the drawer does; the detail owns its own key. */
  @HostListener('document:keydown.escape', ['$event'])
  onEscape(e: Event): void {
    if (e.defaultPrevented) return;
    if (this.viewport.tablet() && this.store.signalsPanelOpen() && !this.store.selectedEvent()) {
      e.preventDefault();
      this.store.toggleSignalsPanel();
      return;
    }
    // "Back to results" — once the drawer, which owns the key while it is open, has closed.
    if (this.store.around() && !this.store.selectedEvent()) {
      e.preventDefault();
      this.backToResults();
    }
  }

  /**
   * "Surrounding events" on an event: the list becomes its neighbours. Where the list was is
   * kept for the way back. The drawer stays where it is docked beside the list; where it
   * covers the list — the phone's layer, the tablet's slide-over — it closes, or the rows that
   * were asked for would be behind it.
   */
  lookAround(ev: EventDto): void {
    if (!this.store.around()) this.aroundTop = this.atHead() ? undefined : this.topRowKey();
    this.store.lookAround(ev);
    if (this.viewport.phone() || this.viewport.tablet()) this.store.selectEvent(null);
  }

  backToResults(): void {
    this.store.leaveAround();
  }

  /** A count on a chip: `412`, `12.4K`, `2.0M` — a range holds more than a page does. */
  readonly fmtCount = fmtShort;
  /** The footer's "of N": in full, as the chart's caption writes it. */
  readonly fmtFull = fmtFull;

  /** A list item as an event, or null for a day separator — the template's discriminator. */
  asEvent(item: ListItem | undefined): EventDto | null {
    return item && !isDaySeparator(item) ? item : null;
  }

  asDay(item: ListItem | undefined): DaySeparator | null {
    return isDaySeparator(item) ? item : null;
  }

  /** The phone's footer under an aggregation, in the table's own words. */
  aggSummary(agg: AggregationDto): string {
    return `${aggRowSummary(agg)} · ${agg.scanned.toLocaleString()} events read`;
  }

  /** Where the list last put its header, and which: the groups or a table take it away, and another comes back. */
  private headerAt: { header: HTMLElement; left: number } | null = null;

  /**
   * The header has no scrollbar, but Tab to a grip past its edge scrolls it: the rows go with it. Its
   * scrolls after the list's own are told by where the list put it, for the list may be further by now.
   */
  onHeaderScroll(e: Event): void {
    const header = e.target as HTMLElement, left = header.scrollLeft;
    if (this.headerAt?.header === header && this.headerAt.left === left) return;
    this.headerAt = { header, left };
    const list = this.eventsScroll()?.nativeElement;
    if (list) list.scrollLeft = left;
  }

  onEventsScroll(e: Event): void {
    const el = e.target as HTMLElement;
    const header = this.columnHeader()?.nativeElement;
    if (header && header.scrollLeft !== el.scrollLeft) header.scrollLeft = el.scrollLeft;
    this.headerAt = header ? { header, left: header.scrollLeft } : null;
    // A repeat set with the same value is free (signal equality), which matters because the
    // anchor path writes the real scrollTop from the library's own after-render pass, and that
    // fires a scroll event of its own.
    const head = el.scrollTop <= 4;
    this.atHead.set(head);
    // One predicate, two consumers: the anchor above and the store's follow mode, which stops
    // writing altogether while the reader is away. Driving both from here is what keeps them
    // from disagreeing — the anchor is the fallback for the frame in which the mode changes,
    // not a second mechanism running alongside it.
    this.store.setFollow(head);
    if (el.scrollHeight - el.scrollTop - el.clientHeight < 400) this.store.loadMore();
  }

  /** The key of the first EVENT row at or under the list's top edge, in the layout being left. */
  private topRowKey(): string | undefined {
    const offset = this.virtualizer.scrollOffset() ?? 0;
    for (const item of this.virtualizer.getVirtualItems()) {
      if (item.end <= offset) continue;
      if (typeof item.key === 'string' && !item.key.startsWith(DAY_KEY_PREFIX)) return item.key;
    }
    return undefined;
  }

  scrollToOlderLogs(): void {
    const last = this.listItems().length - 1;
    // 'auto', not 'smooth': during a tail that index moves on every flush, so a smooth scroll
    // spends its whole duration chasing a target running away from it.
    if (last >= 0) this.virtualizer.scrollToIndex(last, { behavior: 'auto' });
  }

  scrollToNewerLogs(): void {
    this.virtualizer.scrollToOffset(0, { behavior: 'auto' });
  }

  /** As many events are ticked as an export takes. */
  readonly tickedMost = computed(() => this.store.ticked().size >= EXPORT_MAX);
  /** How many are, and that no more can be where that is so. */
  readonly tickedNote = computed(() => {
    const n = this.store.ticked().size.toLocaleString('en-US');
    return !this.tickedMost() ? `${n} selected` : `${n} selected, the most an export takes`;
  });

  /** Download the ticked events in the chosen format. */
  exportNow(format: ExportFormat): void {
    if (this.exporting()) return;
    const events = [...this.store.ticked()].map(([id, t]) => ({ id, t }));
    this.exporting.set(true);
    this.exportError.set(null);
    this.api.exportEvents(events, format).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: ({ blob, count }) => {
        this.exporting.set(false);
        downloadBlob(blob, `ameto-export-${new Date().toISOString().slice(0, 16).replace(/[:-]/g, '')}.${format}`);
        // Not the ones ticked while it was being made.
        this.store.untick(events.map(e => e.id));
        if (count < events.length)
          this.exportError.set(`Exported ${count} of ${events.length} events. The others are no longer stored.`);
      },
      error: (e: Error) => {
        this.exporting.set(false);
        this.exportError.set(e.message);
      },
    });
  }

  /**
   * Back to the head of the tail: scroll there, release anything the hold buffer collected, and
   * start the stream if it is off. It NEVER stops a running tail — the toolbar's toggle is the
   * control that does that, and this button, labelled "Jump to live", used to be wired to the
   * same toggle: pressing it during a tail stopped the stream and (before stop meant freeze)
   * wiped the buffer, while never scrolling anywhere.
   */
  jumpToLive(): void {
    // Follow first, then scroll, so the scroll event this produces re-affirms the mode instead
    // of cancelling it.
    this.store.resumeFollow();
    this.atHead.set(true);
    this.virtualizer.scrollToOffset(0, { behavior: 'auto' });
    if (!this.store.live()) this.store.startLive();
  }

  /** A long press on a row (touch): the message action sheet for that event. */
  openMessageSheet(ev: EventDto): void {
    this.messageSheetEvent.set(ev);
  }

  closeMessageSheet(): void {
    this.messageSheetEvent.set(null);
  }

  /** The sheet's "Open event": the detail for the pressed row. */
  openFromMessageSheet(ev: EventDto): void {
    this.messageSheetEvent.set(null);
    this.store.selectEvent(ev.id);
  }

  /**
   * Drags the drawer's left edge to resize it. The width signal updates live
   * during the drag (zoneless: the signal write drives change detection) and is
   * persisted to localStorage once on release.
   */
  startResize(e: MouseEvent): void {
    e.preventDefault();
    const el = this.drawerEl()?.nativeElement;
    if (!el) return;

    // The drawer is anchored to the right, so its right edge stays fixed while
    // dragging: width = rightEdge − mouseX. Keep at least 340px for the list.
    const rightEdge = el.getBoundingClientRect().right;
    const maxWidth = Math.max(400, window.innerWidth - 340);

    document.body.style.cursor = 'col-resize';
    document.body.style.userSelect = 'none';

    const onMove = (ev: MouseEvent) =>
      this.prefs.setDrawerWidth(Math.min(rightEdge - ev.clientX, maxWidth), false);

    const onUp = () => {
      document.body.style.cursor = '';
      document.body.style.userSelect = '';
      document.removeEventListener('mousemove', onMove);
      document.removeEventListener('mouseup', onUp);
      this.prefs.setDrawerWidth(this.prefs.drawerWidth(), true); // commit
    };

    document.addEventListener('mousemove', onMove);
    document.addEventListener('mouseup', onUp);
  }
}
