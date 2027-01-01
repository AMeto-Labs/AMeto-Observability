import { computed, inject } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { subDays } from 'date-fns';
import { Subscription } from 'rxjs';
import {
  patchState, signalStore, withComputed, withHooks, withMethods, withState,
} from '@ngrx/signals';

import { ApiService } from '../../../core/services/api.service';
import { SearchHistoryService } from '../../../core/services/search-history.service';
import { EventDto, LEVELS, AggregationDto, EventCountsFrameDto, EventGroupsDto } from '../../../core/models/event.model';
import {
  TimePreset, DEFAULT_PRESET,
  parseLevelsFromFilter, parseServicesFromFilter,
  setLevelsClause, setServicesClause, levelsParam,
  parseCustomDate, fmtDateInput, endOfMinuteIso, presetRange, parsePreset, customRangeLabel,
  collectPropPaths, isoToDotNetUtcTicksString, isAggregationQuery, hasSubquery, splitLevels, quoted,
} from './events-filter.util';
import {
  volumeBucketSeconds, zoomMinutes,
  VOLUME_LIVE_WINDOW_MS, VOLUME_LIVE_BUCKET_S, VOLUME_LIVE_EVERY_MS,
} from './events-volume.util';
import { COLUMN_KEY, DEFAULT_COLUMNS, loadColumns, WIDTH_KEY, ColumnWidths, clampWidth, loadWidths } from './event-columns';
import { QUICK_RANGE_LABELS } from '../../../shared/utils/time-range';

/** What the server says after the rows of a search that is a part, before its reason or after it (`EndpointMapper`). */
const PARTIAL = 'Results shown are partial';

/** What of the list's message stands while another page is added to it: the rows it says are missing still are. */
function stillPartial(error: string | null): string | null {
  return error?.includes(PARTIAL) ? error : null;
}

/** Page sizes offered next to the event counter — also the whitelist for the `size` URL param. */
const PAGE_SIZE_OPTIONS = [50, 100, 150, 300, 500];

/**
 * Wrap mode is remembered in two places: the URL (`wrap=1`), so a link opens the way it was
 * shared, and localStorage, so a page opened without one comes back the way it was left.
 */
const WRAP_KEY = 'Ameto-events-wrap';

function loadWrap(): boolean {
  try { return localStorage.getItem(WRAP_KEY) === '1'; } catch { return false; }
}

function saveWrap(on: boolean): void {
  try { localStorage.setItem(WRAP_KEY, on ? '1' : '0'); } catch { /* quota / private mode */ }
}

/**
 * Whether the chart above the list is open. Kept in this browser; closed until the
 * reader asks for it with the filter bar's Chart button.
 */
const CHART_KEY = 'Ameto-events-chart-open';

function loadChartOpen(): boolean {
  try { return localStorage.getItem(CHART_KEY) === '1'; } catch { return false; }
}

function saveChartOpen(on: boolean): void {
  try { localStorage.setItem(CHART_KEY, on ? '1' : '0'); } catch { /* quota / private mode */ }
}

/** For this long a count that has come in answers the same question asked again. */
const VOLUME_FRESH_MS = 15_000;

/**
 * Where the count behind the chart is: nothing asked (an aggregation, or a tail with the chart
 * closed), running, whole, stopped by the server short of the window's start (`volumeError` says
 * why), or not answered at all.
 */
export type VolumeState = 'idle' | 'counting' | 'done' | 'partial' | 'failed';

/** What the list area shows: the events, or their message templates counted. */
export type EventsView = 'events' | 'groups';

/** Where the Groups view's answer stands. */
export type GroupsState = 'idle' | 'loading' | 'done' | 'failed';

/** How many events a look-around reads on each side of its event, a load. */
export const AROUND_PAGE = 50;
/** A look-around reads no further than this from its event, either way. */
const AROUND_REACH_MS = 86_400_000;
/** Its chart: half an hour either side of the event's minute, a minute a bar. */
const AROUND_CHART_HALF_MS = 30 * 60_000;
const AROUND_BUCKET_S = 60;

/** The neighbours a look-around reads: the event's own service, or every service. */
export type AroundScope = 'service' | 'all';

/**
 * Looking around one event (design canvas, "LogsNext-around"): the rows that came just after
 * and just before it, whatever the filter says — the filter is set aside, not changed, and
 * "Back to results" puts the list back as it was.
 */
export interface AroundState {
  /** The event looked around, by value: the list that is put back may not hold it. */
  anchor: EventDto;
  scope: AroundScope;
  /**
   * The rows on the page that the set-aside filter matches, by id — they carry a dot. Null when
   * there is no filter to match, and when the server could not say.
   */
  matches: ReadonlySet<string> | null;
  /** There may be more rows after the newest on the page, and before the oldest. */
  hasLater: boolean;
  hasEarlier: boolean;
  loadingLater: boolean;
  loadingEarlier: boolean;
}

/** The range a zoom left behind — what "Reset zoom" puts back. */
interface ZoomReturn {
  preset: TimePreset;
  from: string;
  to: string;
}

/**
 * Shared empty highlight set. Reused BY IDENTITY so a flush that flashes nothing writes the
 * same reference back and the row bindings that read it are not invalidated. Never mutated.
 */
const EMPTY_IDS: ReadonlySet<string> = new Set<string>();

/** "No client-side service narrowing" — see displayedEvents. Never mutated. */
const EMPTY_SERVICES: ReadonlySet<string> = new Set<string>();

/**
 * Floor under the live buffer. The server hands over LiveTail.PageSize (500) events per poll,
 * and up to eight times that while a tail is catching up. `pageSize * 4` is 200 at the default
 * page size — smaller than a single poll — so the whole buffer turned over between two paints
 * and every row a reader could have started was gone before the next frame. That is why the
 * tail read as illegible rather than merely fast: no amount of smoothing rescues content that
 * is replaced faster than it can be looked at.
 */
const LIVE_BUFFER_MIN = 600;

/**
 * Rows in one flush above which the arrival flash is skipped. A highlight that fires on every
 * visible row marks nothing — past a dozen rows in a frame the stream's own motion IS the
 * signal, and the flash degenerates into a full-list strobe.
 */
const FLASH_MAX_BATCH = 12;

/**
 * How long a just-arrived row stays marked. Must match the wash animation in
 * event-list-row.scss: the class is what starts it, so a shorter window truncates the fade and
 * a longer one only leaves an already-finished animation sitting at its end state.
 */
const FLASH_MS = 900;

/**
 * How far back a tail may be asked to pick up. Bounded on purpose: seeding from the newest row
 * of a day-old page would make the server's first poll come back full, latch its catch-up mode,
 * and deliver history at full rate until it drained — the flood this whole path exists to avoid.
 */
const SEED_WINDOW_MS = 30_000;

/**
 * Hard flush trigger, independent of the frame clock. requestAnimationFrame does not fire in a
 * hidden tab while the tail keeps arriving, so this bounds `pending` without depending on the
 * visibility handler being correct. It is one server page, so a catch-up poll lands as whole
 * pages rather than as one unbounded write.
 */
const LIVE_FLUSH_MAX = 500;

/** Writable state owned by the Events page. */
interface EventsState {
  filterInput: string;
  filter: string;
  timePreset: TimePreset;
  /**
   * The window's bounds as `yyyy-MM-dd HH:mm`, `customTo` '' for "up to now". For a preset they
   * are what the preset resolved to at the last load; the time range popover edits a draft of
   * its own and writes these only when it applies.
   */
  customFrom: string;
  customTo: string;
  events: EventDto[];
  loading: boolean;
  loadingMore: boolean;
  hasMore: boolean;
  error: string | null;
  live: boolean;
  /**
   * Whether the list follows the head of the tail. False while the reader has scrolled away,
   * and then arrivals are held rather than published — see the flush path. Strictly stronger
   * than scroll anchoring: nothing is written, so the measurement rebuild, the level rescan and
   * the per-row transform rewrite cost nothing rather than less, and unlike an anchor it cannot
   * expire when the row it was anchored to falls out of the buffer.
   */
  liveFollow: boolean;
  /** How many events are waiting in the held buffer — the number on the "new events" pill. */
  livePending: number;
  /** Arrivals per second over the last whole second, or 0 on a quiet tail. */
  liveRate: number;
  /** Everything this tail has delivered since it opened, including what the cap has dropped. */
  liveReceived: number;
  /** Rows the buffer cap has discarded on this tail. A tail that drops must say so. */
  liveDropped: number;
  pageSize: number;
  columns: readonly string[];
  columnWidths: ColumnWidths;
  wrapMessages: boolean;
  quickSearch: string;
  backendServices: string[];
  signalsPanelOpen: boolean;
  /** The phone's filter sheet (design canvas, "Телефон — лист фильтров логов"): one sheet in
   *  place of the three dropdowns and the page-size select. Nothing above 640px reads it. */
  filterSheetOpen: boolean;
  /** Single selected event backing the detail drawer (replaces the old expanded-ids set). */
  selectedId: string | null;
  /**
   * The selected event held BY VALUE, so the drawer survives its row being evicted from the
   * live buffer. Deliberately a second place the selection lives, against this store's usual
   * single-source-of-truth doctrine: {@link selectedEvent} reconciles them by id, so the two
   * cannot disagree, and every path that clears `selectedId` clears this in the same patch.
   */
  selectedEventPinned: EventDto | null;
  /**
   * Ids of the events published by the LAST live flush — highlighted briefly, then dropped.
   * Readonly because the set is swapped wholesale rather than mutated: every flush either
   * hands over a fresh set or the shared {@link EMPTY_IDS}, and reusing that identity is what
   * lets a flush that flashes nothing avoid invalidating the row bindings that read it.
   */
  newEventIds: ReadonlySet<string>;
  /** The table a `select … group by …` query answered with; null whenever the page lists events. */
  aggregation: AggregationDto | null;
  /**
   * The count of what the query matches over its whole window, by time and level: the chart, the
   * level chips and "of N". The server's last frame — every frame is the whole answer so far —
   * or null while there is none.
   */
  volume: EventCountsFrameDto | null;
  volumeState: VolumeState;
  /** Why the count stopped ({@link VolumeState} `partial`) or was not answered (`failed`). */
  volumeError: string;
  /**
   * The applied filter's levels, when the count was asked WITHOUT them — it comes back split by
   * level, so one count serves every chip — and the chart draws only these. Null when nothing
   * was set aside (see splitLevels): then every series that came back is a match.
   */
  volumeLevels: readonly string[] | null;
  /** True when the frame counts a tail's last fifteen minutes rather than the range. */
  volumeLive: boolean;
  /**
   * The list area: the events, or the message templates of the same filter and range, counted
   * (design canvas, page `logs-next`, board "LogsNext-groups"). An aggregation's table and a
   * look-around are shown whatever this says; a tail is of events, so it ends the Groups view.
   */
  view: EventsView;
  /** The Groups view's answer; null while there is none. */
  groups: EventGroupsDto | null;
  groupsState: GroupsState;
  /** Why the groups were not answered (`failed`). */
  groupsError: string;
  /** "New only": the templates the server first saw inside the range. */
  groupsNewOnly: boolean;
  chartOpen: boolean;
  zoomReturn: ZoomReturn | null;
  /**
   * The list does not start at the end of the window: it was moved to a bar of the chart, and
   * there are newer rows above its first one.
   */
  hasNewer: boolean;
  loadingNewer: boolean;
  /**
   * The row that was first before newer rows were put above it, with a number that changes on
   * every such load: the page keeps the reader on that row instead of at the new top.
   */
  prependAnchor: { id: string; seq: number } | null;
  /** Non-null while the page looks around one event; `events` is then its neighbours and itself. */
  around: AroundState | null;
  /**
   * A row to bring to the middle of the list, with a number that changes each time: the event a
   * look-around has just read the neighbours of.
   */
  centerOn: { id: string; seq: number } | null;
  /** Changes each time "Back to results" puts the list back: the page puts the reader back in it. */
  aroundReturn: number;
  /**
   * The events ticked for export: `@t` by id. The time is kept with the id because the server finds
   * an event by both, and a tail may have dropped the row by the time it is exported.
   */
  ticked: ReadonlyMap<string, string>;
}

/** The most events one export takes: `EventExportEndpointMapper.MaxEvents`. No more than that can be ticked. */
export const EXPORT_MAX = 2000;

/** Shared empty selection, reused by identity so a patch that clears selection writes
 *  the same reference back and row bindings that read it are not invalidated. */
const NONE_TICKED: ReadonlyMap<string, string> = new Map<string, string>();

/**
 * What the phone's filter sheet applies in one go: the time range, the level and service
 * clauses, the page size and the wrap switch. One load for all of it — through the single
 * mutators each change would be a reload of its own.
 */
export interface FilterSheetDraft {
  preset: TimePreset;
  /** The custom bounds, `yyyy-MM-dd HH:mm`, `to` '' for "up to now"; read for `custom` only. */
  from: string;
  to: string;
  levels: ReadonlySet<string>;
  services: ReadonlySet<string>;
  pageSize: number;
  wrap: boolean;
}

/**
 * Owns all state and logic for the Events page. Provided at the component level
 * (no `providedIn`) so each mount gets a fresh instance. Ported faithfully from the
 * former `EventsComponent`: same query params, same regex clause handling, same
 * progressive-streaming behaviour — only the change-detection plumbing disappears,
 * since `patchState` is inherently reactive.
 */
export const EventsStore = signalStore(
  withState<EventsState>(() => ({
    filterInput: '',
    filter: '',
    timePreset: DEFAULT_PRESET,
    customFrom: '',
    customTo: '',
    events: [],
    loading: false,
    loadingMore: false,
    hasMore: true,
    error: null,
    live: false,
    liveFollow: true,
    livePending: 0,
    liveRate: 0,
    liveReceived: 0,
    liveDropped: 0,
    pageSize: 50,
    columns: DEFAULT_COLUMNS,
    columnWidths: {},
    wrapMessages: false,
    quickSearch: '',
    backendServices: [],
    signalsPanelOpen: false,
    filterSheetOpen: false,
    selectedId: null,
    selectedEventPinned: null,
    newEventIds: EMPTY_IDS,
    aggregation: null,
    volume: null,
    volumeState: 'idle',
    volumeError: '',
    volumeLevels: null,
    volumeLive: false,
    view: 'events',
    groups: null,
    groupsState: 'idle',
    groupsError: '',
    groupsNewOnly: false,
    chartOpen: loadChartOpen(),
    zoomReturn: null,
    hasNewer: false,
    loadingNewer: false,
    prependAnchor: null,
    around: null,
    centerOn: null,
    aroundReturn: 0,
    ticked: NONE_TICKED,
  })),

  withComputed((store) => {
    // activeLevels / selectedServices are derived from filterInput (single source of
    // truth). The dropdowns read/write only the filter string, so there is no separate
    // state to desync.
    const activeLevels = computed(() => parseLevelsFromFilter(store.filterInput()));
    const selectedServices = computed(() => parseServicesFromFilter(store.filterInput()));

    /**
     * True while the APPLIED query is an aggregation — deliberately the applied query and not
     * the draft. Reading the draft made the page disagree with itself: the mode note appeared
     * while a list of events was still on screen, the Live button greyed out mid-stream with
     * rows visibly arriving, and a table could outlive the query that produced it. What is
     * displayed came from `filter`, so what the controls say about it has to come from `filter`.
     */
    const isAggregation = computed(() => isAggregationQuery(store.filter()));
    /** Why the applied query has no live tail, or null when it can have one. */
    const tailless = computed(() =>
      isAggregation()               ? 'An aggregation is a snapshot of a window — there is nothing for a tail to append' :
      hasSubquery(store.filter())   ? 'A query with “in (select …)” looks its values up in a window — a live tail has none' : null);

    /**
     * Events list — narrowed client-side by quick-search, and by the service selection only while
     * the draft in the box differs from the APPLIED filter. Once applied, the server has already
     * answered the service clause — case-insensitively, under every spelling, inside `not` and
     * `or` — and the rows it returned are the answer; filtering them again here could only hide
     * some. For a draft, the selection is a preview: matched case-insensitively, as the server will.
     * Not during a look-around: its rows are an event's neighbours, the filter is set aside, and
     * a draft of one is a question about neither.
     */
    const displayedEvents = computed(() => {
      let evs = store.events();
      const svcs = store.around() !== null || store.filterInput() === store.filter() ? EMPTY_SERVICES : selectedServices();
      if (svcs.size > 0) {
        const wanted = new Set([...svcs].map(s => s.toLowerCase()));
        evs = evs.filter(e => wanted.has((e['@service'] ?? '').toLowerCase()));
      }
      const q = store.quickSearch().trim().toLowerCase();
      if (q) evs = evs.filter(e => (e['@mt'] ?? '').toLowerCase().includes(q));
      return evs;
    });

    const availableServices = computed<string[]>(() => {
      // Merge backend-known services with any additional ones seen in current events.
      const svcs = new Set<string>(store.backendServices());
      for (const ev of store.events()) {
        const svc = ev['@service'];
        if (svc) svcs.add(svc);
      }
      return [...svcs].sort();
    });

    /**
     * What the count says of the RANGE: every level's events, their sum, and how many of them
     * the applied filter's levels take. Null where the loaded rows are all there is to count — a
     * tail, an aggregation, a count that has sent nothing yet — and the chips then count rows,
     * as they always did. During a look-around the count is of ITS hour and scope, so that is
     * what the chips say.
     */
    const rangeCounts = computed(() => {
      const frame = store.volume();
      if (!frame || store.live() || store.volumeLive()) return null;
      const byLevel: Record<string, number> = {};
      let all = 0;
      for (const series of frame.levels) {
        byLevel[series.level.toLowerCase()] = series.count;
        all += series.count;
      }
      const want = store.volumeLevels();
      let matched = all;
      if (want) {
        matched = 0;
        for (const level of want) matched += byLevel[level.toLowerCase()] ?? 0;
      }
      return { byLevel, all, matched };
    });

    /** The rows on the page, whatever the range holds. */
    const loadedCount = computed(() => store.events().length);

    /** The service a look-around is narrowed to; null for every service, and outside one. */
    const aroundService = computed<string | null>(() => {
      const around = store.around();
      return around && around.scope === 'service' ? around.anchor['@service'] ?? null : null;
    });

    /** How many rows of a look-around came after its event, and how many before. */
    const aroundSides = computed(() => {
      const around = store.around();
      if (!around) return null;
      const list = store.events();
      const at = list.findIndex(e => e.id === around.anchor.id);
      return at < 0 ? { after: 0, before: 0 } : { after: at, before: list.length - at - 1 };
    });

    /**
     * Events per level, keyed by the lower-case level name: over the whole range once the count
     * has an answer ({@link rangeCounts}), over the loaded rows until then.
     */
    const levelCounts = computed(() => {
      const range = rangeCounts();
      if (range) return range.byLevel;
      const counts: Record<string, number> = {};
      for (const ev of store.events()) {
        const lvl = (ev['@l'] ?? 'information').toLowerCase();
        counts[lvl] = (counts[lvl] ?? 0) + 1;
      }
      return counts;
    });

    const serviceCounts = computed(() => {
      const counts: Record<string, number> = {};
      for (const ev of store.events()) {
        const svc = ev['@service'];
        if (svc) counts[svc] = (counts[svc] ?? 0) + 1;
      }
      return counts;
    });

    /**
     * How many events the applied query matches in the range — the N of "Showing 50 of N" — or
     * the loaded rows while there is no count. Never less than what is on the page: a count that
     * is still running has not reached the rows the list already shows.
     */
    const totalCount = computed(() => {
      const range = rangeCounts();
      return range ? Math.max(range.matched, store.events().length) : store.events().length;
    });

    /** The number on the ALL chip: every level's events in the range, which the level chips add up to. */
    const allLevelsCount = computed(() => {
      const range = rangeCounts();
      return range ? Math.max(range.all, store.events().length) : store.events().length;
    });

    /** True while the range's numbers are a floor: the count is running, or stopped short. */
    const countIsFloor = computed(() =>
      rangeCounts() !== null && (store.volumeState() === 'counting' || store.volumeState() === 'partial'));

    /**
     * How many rows the live tail retains. Floored at {@link LIVE_BUFFER_MIN} so the buffer is
     * never smaller than one server page — the page-size control is labelled "events per
     * request" and quietly resized this too, which at the default of 50 left the tail holding
     * less than half of what a single poll delivers.
     */
    const liveBufferSize = computed(() => Math.max(store.pageSize() * 4, LIVE_BUFFER_MIN));
    const allLevelsActive = computed(() => activeLevels().size === LEVELS.length);

    const levelsLabel = computed(() => {
      const active = activeLevels();
      if (active.size === LEVELS.length) return 'All levels';
      if (active.size === 1) return [...active][0];
      return `${active.size} levels`;
    });

    const serviceLabel = computed(() => {
      const s = selectedServices();
      if (s.size === 0) return 'All services';
      if (s.size === 1) return [...s][0];
      return `${s.size} services`;
    });

    /**
     * The time range button's label: a preset's name, or the custom window — `Since 17 Oct 09:00`,
     * `17 Oct 09:00 → 13:00` — with its length in `extra`.
     */
    const rangeLabel = computed<{ text: string; extra: string }>(() => {
      const preset = store.timePreset();
      if (preset !== 'custom') return { text: QUICK_RANGE_LABELS[preset], extra: '' };
      return customRangeLabel(parseCustomDate(store.customFrom()), parseCustomDate(store.customTo()));
    });

    /**
     * How many of the three restrictions the phone's filter sheet holds are on — the number on
     * its "Filters · N" button: a window other than the default preset, a narrowed level set,
     * a service selection. The filter text is not one of them: it has its own field.
     */
    const restrictionCount = computed(() =>
      (store.timePreset() !== DEFAULT_PRESET ? 1 : 0)
      + (allLevelsActive() ? 0 : 1)
      + (selectedServices().size > 0 ? 1 : 0));

    const customFromValid = computed(() => !!parseCustomDate(store.customFrom()));
    /** "To" is optional — empty is valid; a non-empty value must parse. */
    const customToValid = computed(() => {
      const v = store.customTo();
      return !v || !!parseCustomDate(v);
    });
    const canSearch = computed(() => customFromValid() && customToValid());

    /** Property paths discovered in the currently loaded events (sorted) — feeds autocomplete. */
    const knownPropPaths = computed<string[]>(() => {
      const set = new Set<string>();
      for (const ev of store.events()) collectPropPaths(ev.props ?? {}, '', set, 0);
      return [...set].sort();
    });

    /**
     * The event backing the detail drawer, or null when nothing is selected.
     *
     * <p>The pin is checked FIRST and by id, so the two sources can never disagree — and while a
     * tail runs it also spares this computed a linear scan of the buffer on every pass. Holding
     * the DTO by value is what stops the drawer deleting itself mid-read: the selection used to
     * be resolved by scanning the live ring buffer, which the tail is constantly evicting, so on
     * a busy stand the selected row fell out within a second, this flipped to null, and the
     * @if in the template unmounted the panel the user was reading — then the list widened into
     * the freed space and re-laid-out every rendered row. A jolt caused entirely by traffic the
     * user did not create.</p>
     */
    const selectedEvent = computed<EventDto | null>(() => {
      const id = store.selectedId();
      if (!id) return null;
      const pinned = store.selectedEventPinned();
      if (pinned?.id === id) return pinned;
      return store.events().find(e => e.id === id) ?? null;
    });

    return {
      activeLevels, selectedServices, displayedEvents, availableServices,
      levelCounts, serviceCounts, totalCount, allLevelsCount, loadedCount, countIsFloor,
      aroundService, aroundSides,
      allLevelsActive, liveBufferSize,
      levelsLabel, serviceLabel, rangeLabel,
      customFromValid, customToValid, canSearch, knownPropPaths, selectedEvent,
      isAggregation, tailless, restrictionCount,
    };
  }),

  withMethods((
    store,
    api = inject(ApiService),
    router = inject(Router),
    route = inject(ActivatedRoute),
    history = inject(SearchHistoryService).forScope('logs'),
  ) => {
    // Streaming subscriptions live in the closure: the previous is torn down before a
    // new one starts, and both are disposed on destroy (via _disposeStreams).
    let querySub: Subscription | undefined;
    let liveSub: Subscription | undefined;
    /** A page of NEWER rows on its way (see loadNewer): its own subscription, so it and an older page can both be in flight. */
    let newerSub: Subscription | undefined;
    let prependSeq = 0;
    // ── The count behind the chart ───────────────────────────────────────
    let volumeSub: Subscription | undefined;
    /** The Groups view's request. */
    let groupsSub: Subscription | undefined;
    /** Asks a tail's chart again every few seconds; nothing else re-asks a count. */
    let volumeTimer: ReturnType<typeof setInterval> | undefined;
    /**
     * The question the count on screen, or on its way, answers: the window, the bar width and
     * the filter without its level picks. See loadVolume for what the same question asked again
     * does; any other question clears the frame, because bars of another filter are not an
     * approximation of this one.
     */
    let volumeKey = '';
    /** What "Back to results" puts back; null outside a look-around. */
    let aroundSaved: {
      events: EventDto[]; ticked: ReadonlyMap<string, string>;
      hasMore: boolean; hasNewer: boolean; reload: boolean; error: string | null;
      selectedId: string | null; selectedEventPinned: EventDto | null; selectedEvent: EventDto | null;
      volume: EventCountsFrameDto | null; volumeState: VolumeState; volumeError: string;
      volumeLevels: readonly string[] | null; volumeKey: string; volumeAt: number;
    } | null = null;
    /** A look-around's reads of rows, and its reads of which rows the filter matches. */
    let aroundSubs: Subscription[] = [];
    let aroundMarkSubs: Subscription[] = [];
    let aroundSeq = 0;
    /** When the last count came in whole (or stopped at its budget), by this browser's clock. */
    let volumeAt = 0;
    // What the RUNNING tail was opened with — the only two things it carries. A mutation
    // that leaves both unchanged needs no reconnect (see loadEvents).
    let liveFilter = '';
    let liveLevels: string | undefined;
    // ── Live buffer ──────────────────────────────────────────────────────
    // The tail publishes ONCE PER FRAME, not once per event. The server coalesces writes on a
    // 100 ms floor and answers a poll with up to a full page, so "one event" is not the unit
    // anything arrives in: a poll lands as a burst of hundreds of SSE frames inside a couple of
    // milliseconds. Publishing each one separately made the page's update rate the arrival rate
    // — a state write, a fresh `events` identity (which busts the virtualizer's measurement
    // memo and rewrites the transform on every rendered row), and a change-detection pass, all
    // several hundred times between two paints the user could actually see. The historical
    // search in this same file has flushed in blocks since it was written (see loadEvents), and
    // Traces buffers its stream for the same reason; the live path was the one that did not.
    //
    // `pending` is OLDEST FIRST — the order the tail streams in — and is reversed at flush.
    let pending: EventDto[] = [];
    // Rows that arrived while the reader was scrolled away from the head, NEWEST FIRST (the
    // shape flushLive already produced). They are merged in by resumeFollow and by nothing
    // else: this is the buffer behind the "N new events" pill.
    let held: EventDto[] = [];
    let flushHandle: number | undefined;
    // Whether `flushHandle` came from requestAnimationFrame or from setTimeout; the two need
    // different cancellers and a host without a frame clock must still be able to stop one.
    let flushIsFrame = false;
    /** ONE expiry timer for the whole highlight window, never one per event. */
    let flashTimer: ReturnType<typeof setTimeout> | undefined;
    /** The recent flushes still inside the highlight window — see {@link flashIdsFor}. */
    let flashRuns: { ids: string[]; at: number }[] = [];
    /** Publishes {@link liveRate} once a second. A third live handle: it must be cancelled
     *  everywhere the flush handle is, or a dead tail goes on reporting a rate. */
    let rateTimer: ReturnType<typeof setInterval> | undefined;
    let rateWindow = 0;
    /** Everything this tail has delivered, counted where it arrives and published on a tick —
     *  it has to keep counting what the cap is about to throw away, but it must not cost a
     *  state write to do it. */
    let received = 0;
    /**
     * Whether the thing that failed was the TAIL. The live error handler sets `live: false`
     * before the banner can be shown, so the Retry button had no way to tell a dead tail from a
     * failed search and answered both with a search — which threw away every live row the user
     * was watching, under a message the server had written as "Reconnect in a moment."
     */
    let liveWasRunning = false;

    function cancelFlushHandle(): void {
      if (flushHandle === undefined) return;
      if (flushIsFrame) cancelAnimationFrame(flushHandle);
      else clearTimeout(flushHandle);
      flushHandle = undefined;
    }

    /** Books the next frame to publish on, unless one is already booked. */
    function scheduleFlush(): void {
      if (flushHandle !== undefined) return;
      if (typeof requestAnimationFrame === 'function') {
        flushIsFrame = true;
        flushHandle = requestAnimationFrame(() => flushLive());
      } else {
        // No frame clock (a non-browser host): a 16 ms timer is the same cadence.
        flushIsFrame = false;
        flushHandle = setTimeout(() => flushLive(), 16) as unknown as number;
      }
    }

    /**
     * Publishes everything that arrived since the last frame in ONE state write.
     *
     * <p>Order is the easy thing to get backwards here. The tail is a FORWARD query
     * (EndpointMapper: `Direction = QueryDirection.Forward`), so it streams OLDEST first, and
     * the old code landed newest-on-top only as a side effect of prepending one event at a
     * time. A batch has to reverse explicitly — without it timestamps run the wrong way inside
     * each ~100 ms chunk and are correct only between chunks, which is the kind of wrongness
     * that looks like a rendering glitch rather than a bug.</p>
     */
    function flushLive(): void {
      cancelFlushHandle();
      if (pending.length === 0) return;
      const batch = pending;
      pending = [];
      batch.reverse();

      // Read per flush, not captured at connect: changing the page size then only resizes the
      // buffer, instead of needing the connection torn down and rebuilt.
      const cap = store.liveBufferSize();
      const kept = store.events();
      const holding = !store.liveFollow();
      // A seeded tail is asked to resume from a row it has already sent, and `from` is
      // inclusive, so the boundary event arrives twice. Dedupe against whichever side the join
      // is actually being made on: while the reader is parked, the newest rows are in the hold
      // buffer and `events` is frozen well behind them, so checking `events` would catch
      // nothing. Same shape loadMore uses.
      const against = holding ? held : kept;
      const fresh = against.length === 0
        ? batch
        : (() => { const seen = new Set(against.map(e => e.id)); return batch.filter(e => !seen.has(e.id)); })();
      if (fresh.length === 0) return;

      // While the reader is parked away from the head the list does not move AT ALL — see
      // liveFollow. Held rows are kept newest-first, the shape flushLive already produced.
      if (holding) {
        const overflow = Math.max(0, held.length + fresh.length - cap);
        held = fresh.concat(held).slice(0, cap);
        patchState(store, {
          livePending: Math.min(store.livePending() + fresh.length, cap),
          liveDropped: store.liveDropped() + overflow,
        });
        return;
      }

      const events = fresh.length >= cap
        ? fresh.slice(0, cap)                                   // already newest-first
        : fresh.concat(kept.slice(0, cap - fresh.length));
      const dropped = Math.max(0, kept.length + fresh.length - cap);
      // ONE patchState for rows AND highlight. @ngrx/signals rebuilds the whole state object
      // per CALL, so the cost is the number of calls rather than the size of the patch: three
      // calls per event became one per frame.
      patchState(store, {
        events,
        newEventIds: flashIdsFor(fresh),
        ...(dropped ? { liveDropped: store.liveDropped() + dropped } : {}),
      });
    }

    /**
     * Ids to flash, as a SLIDING WINDOW over the recent flushes rather than the newest one.
     *
     * <p>Replaces the per-event bookkeeping, which copied the whole id set and armed a timer per
     * arriving event: at rate R that is R²/2 set insertions and R timers a second, each expiry
     * rebuilding an R-element array — the reason the page degraded suddenly rather than
     * gradually, and the reason it went on janking for a second after arrivals stopped. It also
     * fixes what the highlight MEANT: with a one-second window over a buffer this size, above a
     * couple of hundred events a second every rendered row was "new", so the flash marked
     * nothing and the list simply strobed.</p>
     *
     * <p>The window is why this keeps a list of runs instead of one set. Publishing only the
     * newest flush's ids meant a row carried `.is-new` for exactly one flush interval — about
     * 100 ms, the server's coalescing floor — so a 900 ms wash was cut off after a tenth of it
     * and the arrival read as a blink rather than a fade. That is the opposite of the thing
     * this whole path exists to fix. The window costs nothing to hold: a run is only recorded
     * when it is small enough to flash at all, so it is bounded by FLASH_MAX_BATCH per flush
     * over {@link FLASH_MS}.</p>
     */
    function flashIdsFor(batch: EventDto[]): ReadonlySet<string> {
      const now = Date.now();
      flashRuns = flashRuns.filter(r => now - r.at < FLASH_MS);
      if (batch.length <= FLASH_MAX_BATCH) flashRuns.push({ ids: batch.map(e => e.id), at: now });
      if (flashRuns.length === 0) return EMPTY_IDS;

      // Re-armed on every flush so the set is emptied FLASH_MS after arrivals stop, which is
      // the only moment nothing else will come along to expire the tail of the window.
      if (flashTimer !== undefined) clearTimeout(flashTimer);
      flashTimer = setTimeout(() => {
        flashTimer = undefined;
        flashRuns = [];
        patchState(store, { newEventIds: EMPTY_IDS });
      }, FLASH_MS);

      const ids = new Set<string>();
      for (const run of flashRuns) for (const id of run.ids) ids.add(id);
      return ids;
    }

    /**
     * Puts everything the tail delivered onto the list, wherever it currently is.
     *
     * <p>The pair, not just the flush: a flush made while the reader is parked routes into the
     * hold buffer rather than onto the list, so anything that follows with {@link clearNew}
     * would throw those rows away. Both callers — a stop and a stream that died — are ending the
     * tail, and neither may delete rows the user was one click away from reading.</p>
     */
    function landEverything(): void {
      flushLive();
      resumeFollow();
    }

    /**
     * Cancels the pending flush and the highlight, and drops everything the tail was holding.
     *
     * <p>Cancellation lives HERE rather than at each call site because every reset path in this
     * file already goes through it — the aggregation branch, the reload branch, stopLive and the
     * live error handler. A frame that survived one of them would drop rows captured under the
     * OLD query on top of a list that was just emptied for a new one, which is precisely what
     * loadAggregation's "nothing on screen may belong to a query other than the one in the box"
     * forbids.</p>
     */
    function clearNew(): void {
      cancelFlushHandle();
      pending = [];
      held = [];
      if (flashTimer !== undefined) { clearTimeout(flashTimer); flashTimer = undefined; }
      flashRuns = [];
      if (rateTimer !== undefined) { clearInterval(rateTimer); rateTimer = undefined; }
      rateWindow = 0;
      if (store.newEventIds().size || store.livePending() || store.liveRate())
        patchState(store, { newEventIds: EMPTY_IDS, livePending: 0, liveRate: 0 });
    }

    // ── Private helpers ─────────────────────────────────────────────────────
    /** From-instant for a query: parsed customFrom, else one day back. */
    function getFromDate(): Date {
      return parseCustomDate(store.customFrom()) ?? subDays(new Date(), 1);
    }

    /**
     * To-instant for a query (ISO), or undefined when the range is open-ended. The To bound is a
     * minute and the whole of it is in the window: `23:59` reaches the server as the last tick
     * before 00:00 (see endOfMinuteIso). It used to go as 23:59:00.000, which left out the last
     * 59.999 s of the day a "Whole days" window was meant to cover.
     */
    function getToDate(): string | undefined {
      const d = parseCustomDate(store.customTo());
      return d ? endOfMinuteIso(d) : undefined;
    }

    /** The page's range as a request sends it now: for a count asked beside the list, of the same events. */
    function queryRange(): { from: string; to?: string } {
      return { from: getFromDate().toISOString(), to: getToDate() };
    }

    /** Writes a preset's bounds as of now. `custom` leaves the current range untouched. */
    function applyPresetDates(preset: TimePreset): void {
      if (preset === 'custom') return;
      const { from, to } = presetRange(preset);
      patchState(store, { customFrom: from, customTo: to });
    }

    /**
     * Mirrors the toolbar/filter state into the URL query params. `levels` is written as
     * null so any legacy `levels=` param is dropped — the @l clause inside `filter` is
     * the single source of truth. Exposed as `syncUrl` for the page, which rewrites the entry
     * the browser's Back landed on when its URL is older than the state (EventsComponent).
     */
    function syncRoute(): void {
      const queryParams: Record<string, string | null> = {
        filter: store.filter() || null,
        preset: store.timePreset(),
        from: store.customFrom() || null,
        to: store.customTo() || null,
        levels: null,
        size: store.pageSize() === 50 ? null : String(store.pageSize()),
        cols: store.columns() === DEFAULT_COLUMNS && !Object.keys(store.columnWidths()).length
          ? null : JSON.stringify(store.columns()),
        widths: Object.keys(store.columnWidths()).length ? JSON.stringify(store.columnWidths()) : null,
        wrap: store.wrapMessages() ? '1' : null,
        view: store.view() === 'groups' ? 'groups' : null,
        new: store.view() === 'groups' && store.groupsNewOnly() ? '1' : null,
      };
      router.navigate([], { queryParams, replaceUrl: true });
    }

    // ── The count behind the chart, the level chips and "of N" ──────────────────
    function stopVolume(): void {
      volumeSub?.unsubscribe();
      volumeSub = undefined;
      if (volumeTimer !== undefined) { clearInterval(volumeTimer); volumeTimer = undefined; }
    }

    /** No count: an aggregation's table has no events to chart, a tail's are counted for the open chart only. */
    function clearVolume(): void {
      stopVolume();
      volumeKey = '';
      if (store.volume() !== null || store.volumeState() !== 'idle')
        patchState(store, { volume: null, volumeState: 'idle', volumeError: '', volumeLevels: null, volumeLive: false });
    }

    /**
     * Counts what the applied query matches over its whole window (the list reads fifty of them).
     *
     * <p>ASKED WITHOUT THE LEVELS where they can be set aside ({@link splitLevels}): the answer
     * is split by level whatever was asked, so one count gives every chip its number, and a chip
     * toggled afterwards changes which series are drawn, not what has to be counted. It also
     * leaves the server more filters it can answer from the events' headers alone.</p>
     *
     * <p>THE SAME QUESTION IS NOT ASKED TWICE IN A ROW. A level chip, a page size, Search pressed
     * again: the window and what is left of the filter are what they were, so the count that is
     * running goes on, and one that has just come in ({@link VOLUME_FRESH_MS}) stands. An older
     * answer to the same question is asked again QUIETLY: it stays on screen until the new one
     * is whole, where bars redrawn from the newest end would only be the same bars arriving
     * twice. `force` asks regardless — Retry, and a tail's chart on its timer.</p>
     *
     * <p>During a tail the window is the last fifteen minutes and the count is for the chart
     * only: the chips go on counting the rows the tail delivered. During a look-around it is the
     * hour around the event, of its scope and without the filter.</p>
     */
    function volumeQuestion(now: number): {
      key: string; filter: string | undefined; from: string; to: string; bucket: number;
      live: boolean; levels: readonly string[] | null;
    } {
      const around = store.around();
      if (around) {
        // Whole minutes, the event's own in the middle: sixty bars, and the server lays its
        // buckets on the same grid.
        const fromMs = Math.floor(new Date(around.anchor['@t']).getTime() / 60_000) * 60_000 - AROUND_CHART_HALF_MS;
        return {
          key: `around|${around.anchor.id}|${around.scope}`,
          filter: aroundFilter(around),
          from: new Date(fromMs).toISOString(),
          to: new Date(fromMs + 2 * AROUND_CHART_HALF_MS - 1).toISOString(),
          bucket: AROUND_BUCKET_S, live: false, levels: null,
        };
      }
      const live = store.live();
      const fromMs = live ? now - VOLUME_LIVE_WINDOW_MS : getFromDate().getTime();
      const toIso = live ? undefined : getToDate();
      const toMs = toIso ? new Date(toIso).getTime() : now;
      const split = splitLevels(store.filter());
      const bucket = live ? VOLUME_LIVE_BUCKET_S : volumeBucketSeconds(toMs - fromMs);
      const range = live ? 'live'
        : store.timePreset() !== 'custom' ? store.timePreset()
        : `${store.customFrom()}|${store.customTo()}`;
      return {
        key: `${range}|${bucket}|${split.rest}`,
        filter: split.rest || undefined,
        from: new Date(fromMs).toISOString(),
        to: toIso ?? new Date(now).toISOString(),
        bucket, live, levels: split.levels,
      };
    }

    function loadVolume(force = false): void {
      const now = Date.now();
      const { key, filter, from, to, bucket, live, levels } = volumeQuestion(now);
      const answered = store.volume() !== null
        && (store.volumeState() === 'done' || store.volumeState() === 'partial');
      const same = key === volumeKey;
      if (same && !force && (volumeSub !== undefined || (answered && now - volumeAt < VOLUME_FRESH_MS))) {
        patchState(store, { volumeLevels: levels });
        return;
      }

      const quiet = same && answered;
      volumeSub?.unsubscribe();
      volumeSub = undefined;
      volumeKey = key;
      patchState(store, quiet
        ? { volumeLevels: levels }
        : { volume: null, volumeState: 'counting', volumeError: '', volumeLive: live, volumeLevels: levels });

      let last: EventCountsFrameDto | null = null;
      const publish = (frame: EventCountsFrameDto, whole: boolean) => patchState(store, frame.partial
        ? { volume: frame, volumeState: 'partial', volumeError: frame.partial }
        : whole ? { volume: frame, volumeState: 'done', volumeError: '' } : { volume: frame });

      volumeSub = api.streamEventCounts({ filter, from, to, bucket }).subscribe({
        next: frame => {
          last = frame;
          if (!quiet) publish(frame, false);
        },
        complete: () => {
          volumeSub = undefined;
          volumeAt = Date.now();
          if (last) publish(last, true);
          else if (!quiet) patchState(store, { volumeState: 'done' });
        },
        error: (err: Error) => {
          volumeSub = undefined;
          // The answer on screen is still an answer to this question; a refused re-ask leaves it.
          if (quiet) return;
          patchState(store, { volume: null, volumeState: 'failed', volumeError: err?.message || 'The count failed' });
        },
      });
    }

    /**
     * Brings the count in line with what is on the page; every path that changes the question
     * ends here. An aggregation has none. A tail has one only while the chart is open, asked
     * again every {@link VOLUME_LIVE_EVERY_MS} — skipping a turn while the last is still out.
     */
    function refreshVolume(force = false): void {
      if (volumeTimer !== undefined) { clearInterval(volumeTimer); volumeTimer = undefined; }
      if (isAggregationQuery(store.filter()) || store.aggregation() !== null) { clearVolume(); return; }
      if (store.live()) {
        if (!store.chartOpen()) { clearVolume(); return; }
        loadVolume(force);
        volumeTimer = setInterval(() => { if (!volumeSub) loadVolume(true); }, VOLUME_LIVE_EVERY_MS);
        return;
      }
      loadVolume(force);
    }

    /** Opens or collapses the chart, and remembers which. */
    function toggleChart(): void {
      const on = !store.chartOpen();
      patchState(store, { chartOpen: on });
      saveChartOpen(on);
      if (store.live()) refreshVolume();   // a tail is counted for the open chart only
    }

    /** Asks the count again — the strip's Retry. */
    function retryVolume(): void {
      refreshVolume(true);
    }

    // ── The Groups view ─────────────────────────────────────────────────────
    function clearGroups(): void {
      groupsSub?.unsubscribe();
      groupsSub = undefined;
      if (store.groups() !== null || store.groupsState() !== 'idle')
        patchState(store, { groups: null, groupsState: 'idle', groupsError: '' });
    }

    /**
     * Counts the applied filter's events by message template, over the page's range. One answer,
     * not a stream: the server reads the range from its newest end and says, in the answer, how
     * far back it got. The rows of another question are not this one's, so they go at once.
     */
    function loadGroups(): void {
      groupsSub?.unsubscribe();
      patchState(store, { groups: null, groupsState: 'loading', groupsError: '' });
      groupsSub = api.getEventGroups({
        filter: store.filter() || undefined,
        from: getFromDate().toISOString(),
        to: getToDate(),
        newOnly: store.groupsNewOnly(),
      }).subscribe({
        next: groups => {
          patchState(store, { groups, groupsState: 'done' });
          syncRoute();
        },
        error: (err: { error?: { error?: string } }) => {
          // The server's own sentence where it sent one: a syntax error, a budget, a busy server.
          patchState(store, { groupsState: 'failed', groupsError: err?.error?.error?.trim() || 'The groups could not be counted.' });
        },
      });
    }

    /**
     * Shows the events or their groups. Either is the answer to the question on the page, so it is
     * asked afresh — which ends a tail and a look-around: both are of events.
     */
    function setView(view: EventsView): void {
      if (view === store.view()) return;
      if (view === 'groups' && store.live()) endTail();
      patchState(store, { view });
      loadEvents();
    }

    /** "Show events" of a group: the list of the filter narrowed to its template. */
    function showEvents(filter: string): void {
      patchState(store, { view: 'events' });
      applyFilter(filter);
    }

    /** The bell's "See all": every message first seen in the last day — the Groups view, new only, of no filter. */
    function showNewMessages(): void {
      if (store.live()) endTail();
      patchState(store, {
        view: 'groups', groupsNewOnly: true, filterInput: '', filter: '',
        timePreset: DEFAULT_PRESET, zoomReturn: null,
      });
      loadEvents();
    }

    /** "New only": the templates first seen inside the range, or all of them. */
    function setGroupsNewOnly(on: boolean): void {
      if (on === store.groupsNewOnly()) return;
      patchState(store, { groupsNewOnly: on });
      if (store.view() === 'groups') loadGroups();
    }

    // ── Actions ─────────────────────────────────────────────────────────────
    function loadEvents(): void {
      // Another question was asked: its answer is what the page shows, not the look-around.
      dropAround();
      // A preset is relative: it is resolved against the clock on every load rather than frozen
      // when it was picked, or a "Last 15 min" re-applied twenty minutes later would cover 35.
      applyPresetDates(store.timePreset());

      // Every filter, level, time and page-size mutator ends here.
      // `select count(*) …` asks a different question and gets a different answer: a table,
      // over plain JSON. Checked BEFORE the live branch, not after it: a tail running when the
      // user applies an aggregation would otherwise swallow it as a filter change and open
      // /api/events/live?filter=select…, which the server refuses by design — the page then
      // showed a banner telling the user to make an HTTP call themselves. An aggregation is a
      // snapshot, so it ends the tail rather than competing with it.
      const query = store.filter();
      if (isAggregationQuery(query)) {
        liveSub?.unsubscribe();
        liveSub = undefined;
        querySub?.unsubscribe();
        newerSub?.unsubscribe();
        clearNew();
        patchState(store, { live: false });
        clearVolume();
        clearGroups();
        loadAggregation(query);
        return;
      }

      // The groups of the range, in place of its rows: the chart and the level chips stay, they
      // count the same filter.
      if (store.view() === 'groups') {
        querySub?.unsubscribe();
        newerSub?.unsubscribe();
        clearNew();
        liveWasRunning = false;
        patchState(store, {
          loading: false, error: null, events: [], ticked: NONE_TICKED, aggregation: null, hasMore: false,
          selectedId: null, selectedEventPinned: null, hasNewer: false, loadingNewer: false, loadingMore: false,
        });
        refreshVolume();
        loadGroups();
        return;
      }
      clearGroups();

      // The other question a tail refuses, asked by "Every event of each trace…": it ends the tail too, and is a search.
      if (store.live() && hasSubquery(query)) stopLive();

      // Reconnect only for what the tail actually carries. It is opened with a filter and a
      // level set and nothing else, so a time-window or page-size change has nothing to apply.
      if (store.live()) {
        // BOTH halves read the APPLIED query. `activeLevels` is parsed from the draft, so
        // comparing it against liveLevels mixed an applied filter with an unapplied level set:
        // edit the text without pressing Enter, then change the page size, and the tail
        // silently reopened with the OLD filter and the NEW levels — a combination the user
        // never asked for, with the live dot still lit and nothing on screen to say so.
        if (store.filter() !== liveFilter || levelsParam(parseLevelsFromFilter(store.filter())) !== liveLevels)
          startLive();
        return;
      }
      loadList();
      refreshVolume();
    }

    /**
     * Reads the list's first page: the newest rows of the window, or — `top` given — the newest
     * rows at or before that instant, for a list moved to a bar of the chart ({@link jumpTo}).
     * The window, the filter and the count stay what they were; only where the list starts
     * moves, and {@link loadNewer} reads back up from there.
     */
    function loadList(top?: string): void {
      const query = store.filter();
      querySub?.unsubscribe();
      newerSub?.unsubscribe();
      clearNew();
      liveWasRunning = false;

      patchState(store, {
        loading: true, error: null, events: [], ticked: NONE_TICKED, aggregation: null, hasMore: true,
        selectedId: null, selectedEventPinned: null,
        // An older page still on its way was cancelled above, and nothing else would take its flag down.
        hasNewer: top !== undefined, loadingNewer: false, loadingMore: false,
      });

      const acc: EventDto[] = [];
      const size = store.pageSize();
      querySub = api.streamEvents({
        filter: store.filter() || undefined,
        from: getFromDate().toISOString(),
        to: top ?? getToDate(),
        count: size,
        dir: 'backward',
        // The applied filter's levels, as in the tail: `activeLevels` reads the draft.
        levels: levelsParam(parseLevelsFromFilter(store.filter())),
      }).subscribe({
        next: ev => {
          acc.push(ev);
          // Progressive paint: flush every 10 events so long streams feel responsive.
          if (acc.length % 10 === 0) patchState(store, { events: [...acc] });
        },
        complete: () => {
          patchState(store, { events: [...acc], loading: false, hasMore: acc.length >= size });
          syncRoute();
        },
        error: err => {
          const message = (err as Error).message ?? 'Failed to load events';

          // The server tokenises where this client pattern-matches, so it recognises
          // aggregations the regex declines — `select "count"(*)`, anything with a stray
          // character the lexer drops. It answers those by naming the aggregate endpoint, so
          // take it at its word and run the query where it belongs instead of showing the
          // user a banner telling them to make an HTTP call. That makes the server's
          // tokeniser the single definition and the regex merely a fast path.
          if (message.includes('/api/events/aggregate')) { clearVolume(); loadAggregation(query); return; }

          // Keep what arrived. A search stopped by the server's time budget reports an
          // error AFTER streaming real rows, and throwing them away leaves the user with
          // an empty screen and a message, instead of a partial answer and a message
          // explaining why it is partial. A page that came short is the last one, so infinite
          // scroll does not immediately re-fire the same doomed query; a FULL page has more
          // behind it, whatever was said after it — a subquery cut at its limit says it every time.
          patchState(store, {
            events: [...acc],
            hasMore: acc.length >= size,
            error: message,
            loading: false,
          });
        },
      });
    }

    /**
     * Runs an aggregation and keeps the table. The event list is emptied on purpose: nothing
     * on screen may belong to a query other than the one in the box.
     */
    function loadAggregation(query: string): void {
      // An aggregation ENDS a tail — loadEvents tears the stream down before routing here, and
      // the search error handler redirects here too when the server recognises a query this
      // client's regex declined. Either way what is on screen from now on came from a table, so
      // Retry must run the table again. Clearing this in loadEvents' non-live branch alone was
      // not enough: the aggregation branch returns before ever reaching it, so a failed
      // aggregation offered a Retry that reopened a live tail carrying `select … group by …`,
      // which the tail endpoint refuses by design.
      liveWasRunning = false;
      patchState(store, {
        loading: true, error: null, events: [], ticked: NONE_TICKED, aggregation: null, hasMore: false,
        selectedId: null, selectedEventPinned: null, hasNewer: false, loadingNewer: false, loadingMore: false,
      });

      querySub = api.aggregate({
        filter: query,
        from:   getFromDate().toISOString(),
        to:     getToDate(),
      }).subscribe({
        next: agg => {
          patchState(store, { aggregation: agg, loading: false });
          syncRoute();
        },
        error: (err: { error?: { error?: string } }) =>
          patchState(store, {
            loading: false,
            // The server's own sentence — it names the position of a syntax error and the
            // reason a scan stopped, both of which are worth more than "request failed".
            error: err?.error?.error?.trim() || 'The aggregation failed.',
          }),
      });
    }

    /**
     * Loads the next (older) page using the (@t, id) cursor of the oldest loaded event.
     * Triggered when the user scrolls near the bottom of the list.
     */
    function loadMore(): void {
      // A look-around pages by its own two rows (loadAroundSide), never by the scroll.
      if (store.around() || store.live() || store.loading() || store.loadingMore() || !store.hasMore()) return;

      const list = store.events();
      const last = list[list.length - 1];
      if (!last) return;

      const afterTsTicks = isoToDotNetUtcTicksString(last['@t']);

      patchState(store, { loadingMore: true, error: stillPartial(store.error()) });

      const acc: EventDto[] = [];
      const size = store.pageSize();
      querySub?.unsubscribe();
      querySub = api.streamEvents({
        filter: store.filter() || undefined,
        from: getFromDate().toISOString(),
        to: getToDate(),
        count: size,
        dir: 'backward',
        afterId: last.id,
        afterTs: afterTsTicks,
        // The applied filter's levels, as in the tail: `activeLevels` reads the draft.
        levels: levelsParam(parseLevelsFromFilter(store.filter())),
      }).subscribe({
        next: ev => acc.push(ev),
        complete: () => {
          const patch: Partial<EventsState> = { loadingMore: false, hasMore: acc.length >= size };
          if (acc.length > 0) {
            // Deduplicate: cursor overlap can re-emit an event; duplicate ids would
            // otherwise let two rows share a selection.
            const evs = store.events();
            const seen = new Set(evs.map(e => e.id));
            const fresh = acc.filter(e => !seen.has(e.id));
            if (fresh.length > 0) patch.events = [...evs, ...fresh];
          }
          patchState(store, patch);
        },
        error: err => {
          // Same reasoning as loadEvents: append whatever the page delivered before it
          // failed, and stop paging after a short one so a budget-stopped query is not
          // re-issued on the next scroll.
          const patch: Partial<EventsState> = {
            error: (err as Error).message ?? 'Failed to load more events',
            loadingMore: false,
            hasMore: acc.length >= size,
          };
          if (acc.length > 0) {
            const evs = store.events();
            const seen = new Set(evs.map(e => e.id));
            const fresh = acc.filter(e => !seen.has(e.id));
            if (fresh.length > 0) patch.events = [...evs, ...fresh];
          }
          patchState(store, patch);
        },
      });
    }

    /**
     * Loads the page of rows NEWER than the list's first one — the way back up after the list
     * was moved to a bar of the chart. The server reads forward from the first row's (@t, id)
     * cursor and sends oldest first; they go on top newest first.
     */
    function loadNewer(): void {
      if (store.around() || store.live() || store.loading() || store.loadingNewer() || !store.hasNewer()) return;
      const first = store.events()[0];
      if (!first) return;

      patchState(store, { loadingNewer: true, error: stillPartial(store.error()) });

      const acc: EventDto[] = [];
      const size = store.pageSize();
      const land = (failure?: string) => {
        const evs = store.events();
        const seen = new Set(evs.map(e => e.id));
        const fresh = acc.filter(e => !seen.has(e.id)).reverse();
        patchState(store, {
          loadingNewer: false,
          // A full page may have more above it; a short one reached the end of the window. A
          // page that failed is not asked for again by itself.
          hasNewer: failure === undefined && acc.length >= size,
          ...(failure === undefined ? {} : { error: failure }),
          ...(fresh.length > 0
            ? { events: [...fresh, ...evs], prependAnchor: { id: first.id, seq: ++prependSeq } }
            : {}),
        });
      };
      newerSub?.unsubscribe();
      newerSub = api.streamEvents({
        filter: store.filter() || undefined,
        from: getFromDate().toISOString(),
        to: getToDate(),
        count: size,
        dir: 'forward',
        afterId: first.id,
        afterTs: isoToDotNetUtcTicksString(first['@t']),
        // The applied filter's levels, as in the tail: `activeLevels` reads the draft.
        levels: levelsParam(parseLevelsFromFilter(store.filter())),
      }).subscribe({
        next: ev => acc.push(ev),
        complete: () => land(),
        error: err => land((err as Error).message ?? 'Failed to load newer events'),
      });
    }

    /**
     * Moves the list to a bar of the chart: its first page is re-read to end with the bar's last
     * instant. The range, the filter and the count do not change — a click looks, a drag zooms.
     * A bar that ends at or after the window's own end is the head of the list.
     */
    function jumpTo(barEndMs: number): void {
      // A look-around's chart shows where its event sits; its list is not the range's to move.
      if (store.around() || store.aggregation() !== null || isAggregationQuery(store.filter())) return;
      if (store.view() === 'groups') return;   // there is no list to move
      const wasLive = store.live();
      const to = getToDate();
      const windowEnd = to ? new Date(to).getTime() : Date.now();
      // A tail's chart is the last fifteen minutes whatever the range is. A bar the range does
      // not reach has no rows of the range to show: the tail runs on.
      if (wasLive && (barEndMs <= getFromDate().getTime() || barEndMs - VOLUME_LIVE_BUCKET_S * 1000 > windowEnd)) return;
      if (wasLive) endTail();
      // The To bound is inclusive and a bar's end is the next bar's start: one millisecond in.
      if (barEndMs >= windowEnd) loadList();
      else loadList(new Date(barEndMs - 1).toISOString());
      // A tail's chart was its last fifteen minutes; the list is the range's again, so is the count.
      if (wasLive) refreshVolume();
    }

    // ── Surrounding events ──────────────────────────────────────────────────────
    /** The filter a look-around's reads carry: its event's service, or none. */
    function aroundFilter(around: AroundState): string | undefined {
      const service = around.scope === 'service' ? around.anchor['@service'] : undefined;
      return service ? `@service = ${quoted(service)}` : undefined;
    }

    function stopAround(): void {
      for (const sub of aroundSubs) sub.unsubscribe();
      for (const sub of aroundMarkSubs) sub.unsubscribe();
      aroundSubs = [];
      aroundMarkSubs = [];
    }

    /** Ends a look-around with nothing put back: another question was asked, and is loading. */
    function dropAround(): void {
      if (!store.around()) return;
      stopAround();
      aroundSaved = null;
      volumeKey = '';
      patchState(store, { around: null });
    }

    /**
     * Looks around `anchor`: the list becomes the events next to it in time — {@link AROUND_PAGE}
     * after, itself, {@link AROUND_PAGE} before — of its service, with the filter set aside.
     * Nothing of the question is changed: the filter, the range and the list are kept for
     * {@link leaveAround}. Asked again from inside a look-around, it moves to the new event and
     * still goes back to where the first one started.
     */
    function lookAround(anchor: EventDto): void {
      if (store.aggregation() !== null || isAggregationQuery(store.filter())) return;
      const from = store.around();
      if (!from) {
        if (store.live()) {
          // The tail's rows are what is gone back to; its chart was its last fifteen minutes.
          endTail();
          clearVolume();
        }
        // A read still out is cancelled below, so what it had not delivered is read again on
        // the way back — the whole list where its first page was the one in flight.
        aroundSaved = {
          events: store.events(), ticked: store.ticked(), hasMore: store.hasMore(), hasNewer: store.hasNewer(),
          reload: store.loading(), error: store.error(),
          selectedId: store.selectedId(), selectedEventPinned: store.selectedEventPinned(),
          selectedEvent: store.selectedEvent(),
          volume: store.volume(), volumeState: store.volumeState(), volumeError: store.volumeError(),
          volumeLevels: store.volumeLevels(), volumeKey, volumeAt,
        };
      }
      querySub?.unsubscribe();
      querySub = undefined;
      newerSub?.unsubscribe();
      newerSub = undefined;
      clearNew();
      liveWasRunning = false;

      patchState(store, {
        around: {
          anchor,
          // The same service by default; "All services" chosen once stays chosen.
          scope: !anchor['@service'] ? 'all' : from ? from.scope : 'service',
          matches: null, hasLater: false, hasEarlier: false, loadingLater: false, loadingEarlier: false,
        },
        selectedId: anchor.id, selectedEventPinned: anchor,
        hasMore: false, hasNewer: false, loadingMore: false, loadingNewer: false,
      });
      loadAround();
    }

    /** "This service" or "All services": the same event, other neighbours. */
    function setAroundScope(scope: AroundScope): void {
      const around = store.around();
      if (!around || around.scope === scope) return;
      if (scope === 'service' && !around.anchor['@service']) return;
      patchState(store, { around: { ...around, scope } });
      loadAround();
    }

    /**
     * Reads both sides of a look-around's event. Two ordinary reads from the event as a cursor,
     * one each way, each nearest first; the event itself is in neither and is put between them
     * here (the server holds to that in EventsAroundAnAnchorTests). The bound at the event's
     * end of each read is a millisecond wide of it — the cursor is what splits the instant.
     */
    function loadAround(): void {
      const around = store.around();
      if (!around) return;
      stopAround();
      const anchor = around.anchor;
      const at = new Date(anchor['@t']).getTime();
      const filter = aroundFilter(around);
      const cursor = { afterId: anchor.id, afterTs: isoToDotNetUtcTicksString(anchor['@t']) };

      patchState(store, {
        events: [anchor], ticked: NONE_TICKED, loading: true, error: null,
        around: { ...around, matches: null, hasLater: false, hasEarlier: false, loadingLater: false, loadingEarlier: false },
      });

      const later: EventDto[] = [];
      const earlier: EventDto[] = [];
      let open = 2;
      let failure: string | undefined;
      const land = () => {
        if (--open > 0) return;
        const now = store.around();
        if (!now) return;
        const rows = [
          ...later.filter(e => e.id !== anchor.id).reverse(),
          anchor,
          ...earlier.filter(e => e.id !== anchor.id),
        ];
        patchState(store, {
          events: rows, loading: false,
          ...(failure === undefined ? {} : { error: failure }),
          around: {
            ...now,
            // A full page may have more past it; a read that failed is not asked on by itself.
            hasLater: failure === undefined && later.length >= AROUND_PAGE,
            hasEarlier: failure === undefined && earlier.length >= AROUND_PAGE,
          },
          centerOn: { id: anchor.id, seq: ++aroundSeq },
        });
        markAround(rows, true);
      };
      const side = (into: EventDto[], dir: 'forward' | 'backward', from: number, to: number) =>
        api.streamEvents({
          filter, from: new Date(from).toISOString(), to: new Date(to).toISOString(),
          count: AROUND_PAGE, dir, ...cursor,
        }).subscribe({
          next: ev => into.push(ev),
          complete: land,
          error: err => {
            failure ??= (err as Error).message ?? 'Failed to load the surrounding events';
            land();
          },
        });
      aroundSubs = [
        side(later, 'forward', at - 1, at + AROUND_REACH_MS),
        side(earlier, 'backward', at - AROUND_REACH_MS, at + 1),
      ];
      refreshVolume();
    }

    /**
     * Finds which of `rows` the set-aside filter matches — the dots — with one read of the
     * filter itself over the time the rows span, in the look-around's scope. `fresh` starts the
     * set over (a new event, another scope); otherwise the matches join the ones known.
     *
     * <p>Not an error on the page when it fails: the rows are right without it, and what is
     * taken away is the dots and their legend — a row without a dot must not read as "does not
     * match" when nobody could say.</p>
     */
    function markAround(rows: readonly EventDto[], fresh: boolean): void {
      const around = store.around();
      const applied = store.filter();
      if (!around || !applied || rows.length === 0) return;
      if (!fresh && around.matches === null) return;   // it could not be said for the rows before these
      if (fresh) patchState(store, { around: { ...around, matches: EMPTY_IDS } });

      let lo = Infinity, hi = -Infinity;
      for (const row of rows) {
        const t = new Date(row['@t']).getTime();
        if (t < lo) lo = t;
        if (t > hi) hi = t;
      }
      const scope = aroundFilter(around);
      const onPage = new Set(rows.map(r => r.id));
      const found: string[] = [];
      const land = (known: boolean) => {
        const now = store.around();
        if (!now) return;
        if (!known) { patchState(store, { around: { ...now, matches: null } }); return; }
        if (now.matches === null || found.length === 0) return;
        patchState(store, { around: { ...now, matches: new Set([...now.matches, ...found]) } });
      };
      aroundMarkSubs.push(api.streamEvents({
        filter: scope ? `(${scope}) and (${applied})` : applied,
        from: new Date(lo - 1).toISOString(),
        to: new Date(hi + 1).toISOString(),
        // Every row of the span is on the page but those sharing its two end instants.
        count: rows.length + AROUND_PAGE,
        dir: 'backward',
      }).subscribe({
        next: ev => { if (onPage.has(ev.id)) found.push(ev.id); },
        complete: () => land(true),
        error: () => land(false),
      }));
    }

    /** "Load 50 later" and "Load 50 earlier": the next page past the newest row, or the oldest. */
    function loadAroundSide(later: boolean): void {
      const around = store.around();
      if (!around || store.loading()) return;
      if (later ? around.loadingLater || !around.hasLater : around.loadingEarlier || !around.hasEarlier) return;
      const list = store.events();
      const edge = later ? list[0] : list[list.length - 1];
      if (!edge) return;
      const at = new Date(around.anchor['@t']).getTime();
      const edgeAt = new Date(edge['@t']).getTime();

      patchState(store, {
        error: null,
        around: later ? { ...around, loadingLater: true } : { ...around, loadingEarlier: true },
      });

      const acc: EventDto[] = [];
      const land = (failure?: string) => {
        const now = store.around();
        if (!now) return;
        const evs = store.events();
        const seen = new Set(evs.map(e => e.id));
        const fresh = acc.filter(e => !seen.has(e.id));
        const more = failure === undefined && acc.length >= AROUND_PAGE;
        patchState(store, {
          ...(failure === undefined ? {} : { error: failure }),
          ...(fresh.length === 0 ? {}
            : later ? { events: [...[...fresh].reverse(), ...evs], prependAnchor: { id: edge.id, seq: ++prependSeq } }
            : { events: [...evs, ...fresh] }),
          around: later
            ? { ...now, loadingLater: false, hasLater: more }
            : { ...now, loadingEarlier: false, hasEarlier: more },
        });
        markAround(fresh, false);
      };
      aroundSubs.push(api.streamEvents({
        filter: aroundFilter(around),
        from: new Date(later ? edgeAt - 1 : at - AROUND_REACH_MS).toISOString(),
        to: new Date(later ? at + AROUND_REACH_MS : edgeAt + 1).toISOString(),
        count: AROUND_PAGE,
        dir: later ? 'forward' : 'backward',
        afterId: edge.id,
        afterTs: isoToDotNetUtcTicksString(edge['@t']),
      }).subscribe({
        next: ev => acc.push(ev),
        complete: () => land(),
        error: err => land((err as Error).message ?? 'Failed to load more of the surrounding events'),
      }));
    }

    /**
     * "Back to results": the list, the selection and the count are put back as they were when
     * the look-around began. The filter and the range never changed.
     */
    function leaveAround(): void {
      if (!store.around()) return;
      const saved = aroundSaved;
      stopAround();
      stopVolume();
      aroundSaved = null;
      if (!saved || saved.reload) {
        volumeKey = '';
        patchState(store, { around: null });
        loadEvents();
        // The list is read again from its head, and a new read opens with nothing selected. The
        // event that was open is opened again — pinned, for the list has yet to bring it back.
        if (saved?.selectedId) {
          patchState(store, {
            selectedId: saved.selectedId,
            selectedEventPinned: saved.selectedEventPinned ?? saved.selectedEvent,
          });
        }
        return;
      }
      volumeKey = saved.volumeKey;
      volumeAt = saved.volumeAt;
      patchState(store, {
        around: null,
        events: saved.events, ticked: saved.ticked, hasMore: saved.hasMore, hasNewer: saved.hasNewer,
        loading: false, loadingMore: false, loadingNewer: false, error: saved.error,
        selectedId: saved.selectedId, selectedEventPinned: saved.selectedEventPinned,
        volume: saved.volume, volumeState: saved.volumeState, volumeError: saved.volumeError,
        volumeLevels: saved.volumeLevels, volumeLive: false,
        aroundReturn: store.aroundReturn() + 1,
      });
      // A count that had its answer — whole, stopped at its budget, or refused — stands as it
      // was, however long the look took: going back asks the server nothing. One that was still
      // running was cancelled for the hour's, and a tail had none of the range: those are asked.
      const answered = saved.volumeKey !== ''
        && (saved.volumeState === 'done' || saved.volumeState === 'partial' || saved.volumeState === 'failed');
      if (!answered) refreshVolume();
    }

    /**
     * Zooms: the range becomes the selection — the list, the chips and the chart follow it — and
     * the range it replaced is kept for {@link resetZoom}. A zoom inside a zoom keeps the FIRST
     * range: "Reset zoom" goes back to where the reader was before any of them.
     */
    function zoomTo(startMs: number, endMs: number): void {
      if (store.around()) return;
      // A bar is a bucket of the server's grid, and the first and the last of them reach past
      // the window they were counted in. The zoom is of what was asked, and of no time to come.
      const now = Date.now();
      if (!store.live()) {
        const until = getToDate();
        startMs = Math.max(startMs, getFromDate().getTime());
        endMs = Math.min(endMs, until ? new Date(until).getTime() + 1 : now);
      } else {
        endMs = Math.min(endMs, now);
      }
      const { from, to } = zoomMinutes(startMs, endMs);
      const back = store.zoomReturn()
        ?? { preset: store.timePreset(), from: store.customFrom(), to: store.customTo() };
      if (store.live()) endTail();
      patchState(store, {
        customFrom: fmtDateInput(from), customTo: fmtDateInput(to), timePreset: 'custom', zoomReturn: back,
      });
      loadEvents();
    }

    /** Puts back the range the reader had before zooming. */
    function resetZoom(): void {
      const back = store.zoomReturn();
      if (!back || store.around()) return;
      if (store.live()) endTail();
      patchState(store, { timePreset: back.preset, customFrom: back.from, customTo: back.to, zoomReturn: null });
      loadEvents();
    }

    function search(): void {
      if (!store.canSearch()) return;
      patchState(store, { filter: store.filterInput() });
      history.record(store.filterInput());
      loadEvents();
    }

    function applyFilter(filter: string): void {
      patchState(store, { filterInput: filter, filter });
      history.record(filter);
      loadEvents();
    }

    /** Live-syncs the filter draft (drives the syntax-highlight overlay); does NOT search. */
    function setFilterInput(value: string): void {
      patchState(store, { filterInput: value });
    }

    function reset(): void {
      patchState(store, { filterInput: '', filter: '', timePreset: DEFAULT_PRESET, zoomReturn: null });
      loadEvents();
    }

    function resetAll(): void {
      patchState(store, { quickSearch: '' });
      reset();
    }

    /**
     * Picks a preset and loads it. A running tail is stopped first, as {@link seek} stops it: the
     * tail ignores the window, so the click would otherwise change the label and nothing else.
     */
    function setTimePreset(preset: TimePreset): void {
      if (store.live()) endTail();
      patchState(store, { timePreset: preset, zoomReturn: null });
      loadEvents();
    }

    /**
     * Applies an explicit window from the time range popover — `to` '' for "up to now" — and
     * loads it, stopping a running tail as a preset does. Bounds that do not parse, or an end
     * before the start, are refused: the popover keeps Apply disabled for those, and nothing
     * else may get them into the URL.
     */
    function applyRange(from: string, to: string): void {
      const start = parseCustomDate(from);
      const end = to ? parseCustomDate(to) : null;
      if (!start || (to && (!end || end <= start))) return;
      if (store.live()) endTail();
      patchState(store, { customFrom: from, customTo: to, timePreset: 'custom', zoomReturn: null });
      loadEvents();
    }

    /**
     * The level and service pickers rewrite the filter STRING — `setLevelsClause`
     * splices `@l = 'Error' and ` onto the front of whatever is there. Against a `select …`
     * query that produces a sentence in neither language, so every route into them stops here,
     * not only the toolbar buttons the template disables.
     */
    /**
     * The level and service pickers rewrite the filter STRING, and they rewrite the
     * DRAFT — so the question is what the draft is, not what was last applied. Reading the
     * applied query let a chip clicked while an aggregation was half-typed splice
     * `@l = 'Error' and ` onto the front of it and send that, un-asked.
     */
    function clauseEditingBlocked(): boolean { return isAggregationQuery(store.filterInput()); }

    function toggleLevel(level: string): void {
      if (clauseEditingBlocked()) return;
      const next = new Set(store.activeLevels());
      if (next.has(level)) next.delete(level); else next.add(level);
      const filterInput = setLevelsClause(store.filterInput(), next);
      patchState(store, { filterInput, filter: filterInput });
      loadEvents();
    }

    function toggleAllLevels(): void {
      if (clauseEditingBlocked()) return;
      // No @l clause ⇒ all levels; setLevelsClause with the full set strips the clause.
      const filterInput = setLevelsClause(store.filterInput(), new Set<string>(LEVELS));
      patchState(store, { filterInput, filter: filterInput });
      loadEvents();
    }

    function setLevels(levels: Set<string>): void {
      if (clauseEditingBlocked()) return;
      const filterInput = setLevelsClause(store.filterInput(), levels);
      patchState(store, { filterInput, filter: filterInput });
      loadEvents();
    }

    function setServices(svcs: Set<string>): void {
      if (clauseEditingBlocked()) return;
      const filterInput = setServicesClause(store.filterInput(), svcs);
      patchState(store, { filterInput, filter: filterInput });
      loadEvents();
    }

    /** Client-side quick filter over '@mt' (does not re-query the backend). */
    function setQuickSearch(value: string): void {
      patchState(store, { quickSearch: value });
    }

    function setPageSize(n: number): void {
      if (!PAGE_SIZE_OPTIONS.includes(n) || n === store.pageSize()) return;
      patchState(store, { pageSize: n });
      loadEvents();
    }

    function startLive(): void {
      // A tail is a list of events arriving: it takes the page back from the groups.
      if (store.view() === 'groups') { clearGroups(); patchState(store, { view: 'events' }); }
      // Unsubscribe first: this is also the restart path when the filter or the level
      // selection changes mid-tail, and leaving the old stream running would interleave
      // rows the new filter excludes.
      liveSub?.unsubscribe();
      // A backward search started before the tail (toggling live off and straight back on
      // leaves one in flight) still owns its subscription, and its completion handler
      // replaces `events` wholesale without consulting live(). Left running it drops a page
      // of history on top of the live rows, or sets an error banner while the live dot is on.
      querySub?.unsubscribe();
      querySub = undefined;
      newerSub?.unsubscribe();
      newerSub = undefined;
      // This is also the RESTART path — loadEvents reconnects when the filter or the level set
      // changes mid-tail — and it was the only reset in this file that emptied `newEventIds`
      // without cancelling what feeds it. Rows captured under the old query would then land on
      // the new list a frame later, and a second's worth of expiry timers went on firing
      // against state they no longer described.
      clearNew();

      // A tail is another question too; and the rows of a look-around are not rows it continues.
      const wasAround = store.around() !== null;
      dropAround();

      const nextFilter = store.filter();
      const nextLevels = levelsParam(parseLevelsFromFilter(nextFilter));
      // Restarting on the SAME question is a continuation, not a new answer. This is a
      // deliberate softening of "nothing on screen may belong to a query other than the one in
      // the box": the guard is that the query is byte-identical, and when it is not, the list is
      // still emptied exactly as before.
      const sameQuery = !wasAround && liveFilter === nextFilter && liveLevels === nextLevels;
      liveFilter = nextFilter;
      liveLevels = nextLevels;
      received = 0;

      // Where the tail picks up. Seeding is what lets it CONTINUE the list instead of replacing
      // it with a blank panel, which is the roughest single moment on this page: press Live,
      // lose the search you just ran, read a false "no events match", then take an avalanche out
      // of nowhere. See SEED_WINDOW_MS for why it is bounded.
      const floor = new Date(Date.now() - SEED_WINDOW_MS).toISOString();
      const newest = sameQuery ? store.events()[0]?.['@t'] : undefined;
      // Keep the list only when the tail can actually CONTINUE it — same question, and a newest
      // row inside the seed window. Keeping it otherwise would prepend the last thirty seconds
      // onto a page from yesterday and leave a silent day-wide hole in the middle of a list
      // that reads as one continuous run of time. That is a different lie from the blank panel,
      // not a smaller one, so the old clearing behaviour is kept for exactly that case.
      const continues = !!newest && newest > floor;
      const from = continues ? newest : floor;

      patchState(store, {
        live: true, error: null, newEventIds: EMPTY_IDS,
        // The read cancelled above — a list's page, a look-around's two sides — is not coming.
        loading: false, loadingMore: false,
        livePending: 0, liveRate: 0, liveReceived: 0, liveDropped: 0,
        // A tail is the head of the stream: nothing is "newer" than where it writes.
        hasNewer: false, loadingNewer: false,
        // The table belongs to the query it came from. Leaving it up while a tail runs put a
        // snapshot of totals on screen with the live dot lit beside it.
        aggregation: null,
        // Follow is reset only where the LIST is: this function is also the restart path, and a
        // tab coming back from the background travels it with the reader still parked halfway
        // down. Forcing follow there would answer "I was reading this" by writing over it.
        // Where the list IS cleared there is nothing to be parked in front of, so the head is
        // the only sensible place to be.
        // And below an emptied list there may be anything: what was known of the old one's end
        // (a short page, a look-around's fifty) says nothing of the rows under the tail's.
        ...(continues ? {} : {
          events: [], ticked: NONE_TICKED, selectedId: null, selectedEventPinned: null, liveFollow: true, hasMore: true,
        }),
      });

      liveWasRunning = true;
      openTail(from);
      refreshVolume();
    }

    /**
     * Opens the stream itself and nothing else — no state is reset here.
     *
     * <p>Split out of {@link startLive} because {@link resumeLive} must NOT travel the rest of
     * it. A tab coming back from the background is not a new question: routing it through the
     * full start discarded the hold buffer the reader had parked in front of, and — once the
     * pause outlasted the seed window, which ten seconds on another tab is enough to do — took
     * the `continues` branch and wiped the list, the selection and the pinned drawer with it.</p>
     */
    function openTail(from: string): void {
      liveSub?.unsubscribe();
      rateWindow = 0;
      if (rateTimer !== undefined) clearInterval(rateTimer);
      // Arrivals per second, counted in the tail and published once a second. One interval for
      // the whole stream — the counter resets each tick, so a tail that goes quiet decays to 0
      // instead of freezing on its last busy reading.
      rateTimer = setInterval(() => {
        patchState(store, { liveRate: rateWindow, liveReceived: received });
        rateWindow = 0;
      }, 1000);

      liveSub = api.streamLive({ filter: liveFilter || undefined, levels: liveLevels, from }).subscribe({
        next: ev => {
          // Everything here is O(1) and touches NO state. The whole point of the buffer is that
          // an arriving event costs a push; the counters are closure variables for the same
          // reason — a patchState per event is exactly what this path used to do.
          pending.push(ev);
          rateWindow++;
          received++;
          if (pending.length >= LIVE_FLUSH_MAX) flushLive();
          else scheduleFlush();
        },
        error: (err: Error) => {
          // Say WHY it stopped. The tail reports a blown poll budget or a server too busy
          // to keep it fed through a query-error frame carrying a real sentence, and
          // discarding it left the toggle flipping itself off for no visible reason.
          liveSub = undefined;
          // Everything buffered belongs to the stream that just died, but it is also the last
          // thing the user will get — land it before tearing the buffer down, so the list ends
          // where the tail ended rather than a frame short of it. Publishing alone is not
          // enough: with the reader parked, a flush routes into the hold buffer, which clearNew
          // then drops — a stream that failed would silently delete every row behind the pill.
          landEverything();
          clearNew();
          patchState(store, { live: false, error: err?.message || 'Live tail stopped' });
          refreshVolume();
        },
      });
    }

    /**
     * Stops the tail and FREEZES what is on screen.
     *
     * <p>It used to re-run a backward search over the toolbar's window. That answered a
     * different question from the one being asked: the universal reason to stop a tail is
     * "something went past, hold it so I can read it", and for the default 1d preset the reload
     * returned a page from a completely different part of the timeline, with the selection
     * dropped and the scroll position gone — a second full-screen flicker immediately after the
     * one starting Live had caused. Reloading is still one click away (Apply), but it is now
     * something the user asks for rather than something stop implies.</p>
     */
    function stopLive(): void {
      endTail();
      // The chips and the chart go back to the range; the rows stay the tail's.
      refreshVolume();
    }

    /**
     * {@link stopLive} without the count: for a path that goes on to load, which asks for the
     * count of what it loads — asking here as well would start one only to cancel it.
     */
    function endTail(): void {
      patchState(store, { live: false });
      liveSub?.unsubscribe();
      liveSub = undefined;
      liveWasRunning = false;
      // Freeze everything the tail actually delivered, not everything it managed to publish:
      // the buffer and the held rows are both part of what the user pressed stop to look at,
      // and clearNew below drops whatever is still in them.
      landEverything();
      clearNew();
    }

    /**
     * Suspends the tail without ending it — the tab went to the background.
     *
     * <p>`live` stays true so the toggle does not flicker, and `events` is untouched. Both other
     * live surfaces on this client already gate on document.hidden; this tail was the one that
     * kept taking a server search slot every hundred milliseconds for a page nobody was looking
     * at, and then dumped the backlog the moment it came back. The frame clock it now publishes
     * on does not run in a hidden tab either, so stopping is the honest behaviour rather than
     * buffering indefinitely.</p>
     */
    function pauseLive(): void {
      if (!store.live() || !liveSub) return;
      liveSub.unsubscribe();
      liveSub = undefined;
      if (rateTimer !== undefined) { clearInterval(rateTimer); rateTimer = undefined; }
      // Publish what already arrived rather than stranding it in the buffer.
      flushLive();
      cancelFlushHandle();
      patchState(store, { liveRate: 0 });
      stopVolume();                       // a hidden tab asks for no chart either
      volumeKey = '';                     // and the count it may have cut short is not "on its way"
    }

    /**
     * Re-opens a tail suspended by {@link pauseLive}, keeping everything the reader had.
     *
     * <p>Picks up from the newest row actually held — which is the HOLD buffer's head, not the
     * list's, whenever the reader is parked, since those rows are newer than anything on screen.
     * Clamped to the same seed floor as a fresh start, for the same reason: an unbounded seed
     * makes the server's first poll come back full and latch its catch-up mode.</p>
     *
     * <p>A pause longer than that floor therefore leaves a gap. That is a real cost and it is
     * the lesser one: the alternative on the table was to treat the return as a new question and
     * throw away the reader's list, their place in it and the row they had open, which is a
     * larger loss and one they did not ask for by switching tabs.</p>
     */
    function resumeLive(): void {
      if (!store.live() || liveSub) return;
      const floor = new Date(Date.now() - SEED_WINDOW_MS).toISOString();
      const newest = held[0]?.['@t'] ?? store.events()[0]?.['@t'];
      openTail(newest && newest > floor ? newest : floor);
      refreshVolume();
    }

    /**
     * Whether the list follows the head. Driven by the scroll position: the moment the reader
     * moves off the top the tail stops writing, and arrivals pile up behind the pill instead.
     */
    function setFollow(on: boolean): void {
      if (on === store.liveFollow()) return;
      if (on) resumeFollow();
      else patchState(store, { liveFollow: false });
    }

    /**
     * Merges everything held while the reader was away and follows the head again.
     *
     * <p>`held` is ALREADY newest-first — flushLive reversed each batch before holding it — so
     * this must not reverse again. That is the second of the two places in this file where wire
     * order can go silently wrong, and the symptom is identical to the first: timestamps that
     * run the wrong way inside a block and correctly between blocks.</p>
     */
    function resumeFollow(): void {
      const batch = held;
      held = [];
      if (batch.length === 0) {
        if (!store.liveFollow() || store.livePending())
          patchState(store, { liveFollow: true, livePending: 0 });
        return;
      }
      const cap = store.liveBufferSize();
      const kept = store.events();
      const seen = new Set(kept.map(e => e.id));
      const fresh = batch.filter(e => !seen.has(e.id));
      const events = fresh.length >= cap
        ? fresh.slice(0, cap)
        : fresh.concat(kept.slice(0, cap - fresh.length));
      const dropped = Math.max(0, kept.length + fresh.length - cap);
      patchState(store, {
        events, liveFollow: true, livePending: 0,
        // The merge evicts too, and a tail that drops must say so wherever it drops.
        ...(dropped ? { liveDropped: store.liveDropped() + dropped } : {}),
        // Deliberately no flash: everything here is new, so flashing it would mark the whole
        // list — the same thing FLASH_MAX_BATCH exists to prevent on a fast tail.
        newEventIds: EMPTY_IDS,
      });
    }

    /**
     * Recovers from whatever actually failed — the tail, or a search.
     *
     * <p>Both used to answer with a search, which for a dead tail deleted every live row the
     * user still had on screen.</p>
     */
    function retry(): void {
      if (store.around()) loadAround();
      else if (liveWasRunning) startLive();
      else loadEvents();
    }

    function toggleLive(): void {
      // An aggregation is a snapshot of a window, not a stream: there is nothing for a tail to
      // append to a table of totals. A subquery's values are looked up in a window as well.
      if (!store.live() && store.tailless()) return;
      if (store.live()) stopLive(); else startLive();
    }

    /**
     * Applies a [from, to] window chosen from a timestamp context-menu action (± seek,
     * "events after/before this"). Routes through the normal load path so the toolbar
     * date filter reflects the window and it persists to the URL (loadEvents → syncRoute) —
     * the same behaviour as the filter / bind-time context-menu actions. The filter string
     * is left untouched (the seek only moves the time window).
     *
     * The date inputs are minute-precision, so both bounds are floored to the minute: From
     * starts at the start of its minute, and the To minute is in the window whole (getToDate),
     * so the picked event stays inside an otherwise sub-minute (± seconds) window.
     */
    function seek(from: Date, to: Date): void {
      if (store.live()) endTail();
      const floorMin = (d: Date) => new Date(Math.floor(d.getTime() / 60_000) * 60_000);
      patchState(store, {
        customFrom: fmtDateInput(floorMin(from)),
        customTo: fmtDateInput(floorMin(to)),
        timePreset: 'custom',
        zoomReturn: null,
      });
      loadEvents();
    }

    /**
     * Zooms the active query window to an explicit [from, to] range and reloads.
     * Drives the log-volume histogram's click-to-zoom. Reuses the normal reload
     * path (loadEvents) and only rewrites the time bounds — the filter string is
     * left untouched.
     */
    function setTimeRange(fromIso: string, toIso: string): void {
      patchState(store, {
        customFrom: fmtDateInput(new Date(fromIso)),
        customTo: fmtDateInput(new Date(toIso)),
        timePreset: 'custom',
        zoomReturn: null,
      });
      loadEvents();
    }

    /** A row's timestamp was chosen as the start/end of the active time range. */
    function onTimeRangeBound(e: { side: 'from' | 'to'; date: Date }): void {
      if (e.side === 'from') patchState(store, { customFrom: fmtDateInput(e.date), timePreset: 'custom', zoomReturn: null });
      else patchState(store, { customTo: fmtDateInput(e.date), timePreset: 'custom', zoomReturn: null });
      loadEvents();
    }

    /**
     * Selects the event for the detail drawer; pass null to close it. The DTO is pinned
     * alongside the id — see {@link EventsState.selectedEventPinned} — so a live tail evicting
     * the row does not close the panel under the reader.
     */
    function selectEvent(id: string | null): void {
      patchState(store, {
        selectedId: id,
        selectedEventPinned: id ? store.events().find(e => e.id === id) ?? null : null,
      });
    }

    /** Row click: open the drawer for this event, or close it when it is already open. */
    function toggleEvent(id: string): void {
      selectEvent(store.selectedId() === id ? null : id);
    }

    /** Tick or untick one event for export. With {@link EXPORT_MAX} ticked no other can be. */
    function toggleSelection(ev: EventDto): void {
      const ticked = new Map(store.ticked());
      if (!ticked.delete(ev.id)) {
        if (ticked.size >= EXPORT_MAX) return;
        ticked.set(ev.id, ev['@t']);
      }
      patchState(store, { ticked });
    }

    /** Tick every event the list shows, the first {@link EXPORT_MAX} of them: not the rows a service draft or the quick search hides. */
    function selectAll(): void {
      patchState(store, { ticked: new Map(store.displayedEvents().slice(0, EXPORT_MAX).map(e => [e.id, e['@t']])) });
    }

    /** Clears the ticks of these events. */
    function untick(ids: readonly string[]): void {
      const without = (ticked: ReadonlyMap<string, string>) => {
        const left = new Map(ticked);
        for (const id of ids) left.delete(id);
        return left;
      };
      patchState(store, { ticked: without(store.ticked()) });
      if (aroundSaved) aroundSaved.ticked = without(aroundSaved.ticked);   // or they would be back with the results
    }

    /** Clear every tick. */
    function clearSelection(): void {
      patchState(store, { ticked: NONE_TICKED });
    }

    /** Flips wrap mode and remembers it — in the URL and in localStorage (see WRAP_KEY). */
    function toggleWrap(): void {
      const on = !store.wrapMessages();
      patchState(store, { wrapMessages: on });
      saveWrap(on);
      syncRoute();
    }

    function setColumns(columns: readonly string[], widths = store.columnWidths()): void {
      if (!columns.length) return;
      patchState(store, { columns, columnWidths: widths });
      try {
        localStorage.setItem(COLUMN_KEY, JSON.stringify(columns));
        localStorage.setItem(WIDTH_KEY, JSON.stringify(widths));
      } catch { /* private mode */ }
      syncRoute();
    }

    function setColumnWidth(id: string, width: number | null): void {
      if (!store.columns().includes(id)) return;
      const widths = { ...store.columnWidths() };
      if (width === null) delete widths[id];
      else if (Number.isFinite(width)) widths[id] = clampWidth(id, width);
      else return;
      patchState(store, { columnWidths: widths });
      try {
        // This width alone is the reader's own: the columns and the other widths may be a shared link's.
        const own: Record<string, number> = { ...loadWidths(null) };
        delete own[id];
        if (id in widths) own[id] = widths[id];
        localStorage.setItem(WIDTH_KEY, JSON.stringify(own));
      } catch { /* private mode */ }
      syncRoute();
    }

    function toggleSignalsPanel(): void {
      patchState(store, { signalsPanelOpen: !store.signalsPanelOpen() });
    }

    function openFilterSheet(): void {
      patchState(store, { filterSheetOpen: true });
    }

    function closeFilterSheet(): void {
      patchState(store, { filterSheetOpen: false });
    }

    /**
     * The phone's filter sheet, applied: the level and service clauses are spliced into the
     * draft exactly as the pickers splice them, the window is set as a preset or a custom
     * range would set it, the page size and wrap as their controls would — and ONE load runs
     * for the lot, where the single mutators would each have run their own. A running tail is
     * stopped only when the window moved, as {@link setTimePreset} and {@link applyRange} stop
     * it: the tail ignores the window, and nothing else here needs it stopped. Custom bounds
     * that do not parse, or an end before the start, leave the window as it was, as
     * {@link applyRange} refuses them.
     */
    function applyFilterSheet(draft: FilterSheetDraft): void {
      let filterInput = store.filterInput();
      // An aggregation has no level or service clause to splice — see clauseEditingBlocked.
      if (!isAggregationQuery(filterInput)) {
        filterInput = setServicesClause(setLevelsClause(filterInput, new Set(draft.levels)), new Set(draft.services));
      }

      const patch: Partial<EventsState> = { filterInput, filter: filterInput };
      // The window moved: another preset, a preset turned into fixed bounds, or other bounds. A
      // custom window re-applied as it stands is no move — the sheet is reopened to change the
      // levels under it more often than not — so a tail under it keeps running.
      let windowMoved = false;
      if (draft.preset !== 'custom') {
        if (draft.preset !== store.timePreset()) {
          patch.timePreset = draft.preset;
          windowMoved = true;
        }
      } else {
        const start = parseCustomDate(draft.from);
        const end = draft.to ? parseCustomDate(draft.to) : null;
        if (start && (!draft.to || (end && end > start))) {
          windowMoved = store.timePreset() !== 'custom'
            || draft.from !== store.customFrom() || draft.to !== store.customTo();
          patch.customFrom = draft.from;
          patch.customTo = draft.to;
          patch.timePreset = 'custom';
        }
      }
      if (windowMoved && store.live()) endTail();
      if (windowMoved) patch.zoomReturn = null;

      if (PAGE_SIZE_OPTIONS.includes(draft.pageSize)) patch.pageSize = draft.pageSize;
      if (draft.wrap !== store.wrapMessages()) {
        patch.wrapMessages = draft.wrap;
        saveWrap(draft.wrap);
      }
      patchState(store, { ...patch, filterSheetOpen: false });
      loadEvents();
    }

    /** Lazily fetches the full backend service list on first use (static per session). */
    function loadBackendServices(): Promise<void> {
      if (store.backendServices().length > 0) return Promise.resolve();
      return new Promise<void>(resolve => {
        api.getServiceNames().subscribe({
          next: s => { patchState(store, { backendServices: s }); resolve(); },
          error: () => resolve(),
        });
      });
    }

    /** Restores state from URL query params (call from the component's ngOnInit), then loads. */
    function initFromUrl(): void {
      const qp = route.snapshot.queryParamMap;
      const urlFilter = qp.get('filter') ?? '';
      const urlPreset = parsePreset(qp.get('preset'));
      const urlFrom = qp.get('from') ?? '';
      const urlTo = qp.get('to') ?? '';
      const urlLevels = qp.get('levels');
      const urlSize = Number(qp.get('size'));
      const urlWrap = qp.get('wrap');
      const urlGroups = qp.get('view') === 'groups';

      // A preset is relative, so a link carrying one opens on that preset from NOW — the `from`
      // beside it is only where the window started when the link was made. Explicit bounds are
      // read for a custom window, and for a link whose preset this build no longer has.
      const relative = urlPreset !== null && urlPreset !== 'custom';
      const timePreset: TimePreset = relative ? urlPreset : urlFrom ? 'custom' : DEFAULT_PRESET;

      const patch: Partial<EventsState> = {
        filterInput: urlFilter, filter: urlFilter, timePreset,
        // The link's own wrap wins; without one, the page comes back the way it was left.
        columns: loadColumns(qp.get('cols')),
        columnWidths: loadWidths(qp.get('widths') ?? (qp.get('cols') != null ? '{}' : null)),
        wrapMessages: urlWrap === null ? loadWrap() : urlWrap === '1',
        view: urlGroups ? 'groups' : 'events',
        groupsNewOnly: urlGroups && qp.get('new') === '1',
      };
      if (PAGE_SIZE_OPTIONS.includes(urlSize)) patch.pageSize = urlSize;
      if (timePreset === 'custom') { patch.customFrom = urlFrom; patch.customTo = urlTo; }
      patchState(store, patch);

      if (urlLevels) {
        // Legacy: old URLs carried a separate `levels=` param. Apply it only when the
        // filter has no @l clause yet (avoids a duplicate clause on reload).
        const alreadyInFilter = /@l\s*(=|<>|!=|(not\s+)?in\b)/i.test(urlFilter);
        if (!alreadyInFilter) {
          const lvlSet = new Set(urlLevels.split(',').filter(Boolean));
          if (lvlSet.size < LEVELS.length) {
            const clause = lvlSet.size === 1
              ? `@l = '${[...lvlSet][0]}'`
              : `@l in [${[...lvlSet].map(l => `'${l}'`).join(', ')}]`;
            const base = urlFilter.trim();
            const merged = base ? `${clause} and ${base}` : clause;
            patchState(store, { filterInput: merged, filter: merged });
          }
        }
      }

      loadEvents();
    }

    /**
     * @internal Disposes active SSE streams and every live handle; invoked from the onDestroy
     * hook. Cancels directly rather than through {@link clearNew}, so nothing patches state on
     * a store that is being torn down.
     */
    function _disposeStreams(): void {
      querySub?.unsubscribe();
      liveSub?.unsubscribe();
      newerSub?.unsubscribe();
      stopAround();
      stopVolume();
      groupsSub?.unsubscribe();
      cancelFlushHandle();
      pending = [];
      held = [];
      if (flashTimer !== undefined) { clearTimeout(flashTimer); flashTimer = undefined; }
      flashRuns = [];
      if (rateTimer !== undefined) { clearInterval(rateTimer); rateTimer = undefined; }
    }

    return {
      setView,
      setGroupsNewOnly,
      retryGroups: loadGroups,
      showEvents,
      showNewMessages,
      queryRange,
      initFromUrl,
      loadEvents,
      loadMore,
      loadNewer,
      jumpTo,
      zoomTo,
      resetZoom,
      toggleChart,
      retryVolume,
      lookAround,
      setAroundScope,
      loadAroundSide,
      leaveAround,
      search,
      applyFilter,
      setFilterInput,
      reset,
      resetAll,
      setTimePreset,
      applyRange,
      toggleLevel,
      toggleAllLevels,
      setLevels,
      setServices,
      setQuickSearch,
      setPageSize,
      toggleLive,
      startLive,
      pauseLive,
      resumeLive,
      setFollow,
      resumeFollow,
      retry,
      seek,
      setTimeRange,
      onTimeRangeBound,
      selectEvent,
      toggleEvent,
      toggleSelection,
      selectAll,
      untick,
      clearSelection,
      toggleWrap,
      setColumns,
      setColumnWidth,
      syncUrl: syncRoute,
      toggleSignalsPanel,
      openFilterSheet,
      closeFilterSheet,
      applyFilterSheet,
      loadBackendServices,
      _disposeStreams,
    };
  }),

  withHooks({
    onDestroy(store) {
      store._disposeStreams();
    },
  }),
);
