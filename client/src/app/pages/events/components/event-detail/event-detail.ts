import {
  Component, computed, signal, inject, HostListener,
  input, output, ChangeDetectionStrategy, effect, untracked,
  viewChild, TemplateRef, ViewContainerRef, linkedSignal,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { forkJoin, of } from 'rxjs';
import { switchMap, catchError, map } from 'rxjs/operators';
import { DomSanitizer } from '@angular/platform-browser';
import { NgTemplateOutlet, DatePipe } from '@angular/common';
import { LucideAngularModule } from 'lucide-angular';

import { EventDto, levelShort } from '../../../../core/models/event.model';
import { SpanDto, TraceGap } from '../../../../core/models/span.model';
import { BottomSheetComponent } from '../../../../shared/components/bottom-sheet/bottom-sheet';
import { MetricSeriesDto } from '../../../../core/models/metric.model';
import { UserPreferencesService } from '../../../../core/services/user-preferences.service';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { ViewPermission } from '../../../../core/models/auth.model';
import { renderMessageHtml } from '../../../../shared/utils/clef-renderer';
import { serviceColor } from '../../../../shared/utils/service-color';
import { copyToClipboard } from '../../../../shared/utils/clipboard';
import { downloadBlob } from '../../../../shared/utils/download';
import { gapNote, noSpansGapNote, spansAfterReading } from '../../../../shared/utils/trace-gap';
import { ReadAgainComponent } from '../../../../shared/components/read-again/read-again';
import { JsonViewerComponent } from '../../../../shared/components/json-viewer/json-viewer';
import { DocumentViewComponent } from '../../../../shared/components/document-view/document-view';
import { DocTarget, PropDocument, propDocument } from '../../../../shared/utils/document-tree';
import { jvJoinKey } from '../../../../shared/components/json-viewer/json-viewer.actions';
import { MetricSparkComponent } from '../../../../shared/components/metric-spark/metric-spark';
import { ModalComponent } from '../../../../shared/components/ui';
import { PropertyMenuComponent } from '../../../../shared/components/property-menu/property-menu';
import {
  JsonViewerActions, jvLiteral, jvWildcard,
} from '../../../../shared/components/json-viewer/json-viewer.actions';
import { ContextMenuService, OverlayPanelRef } from '../../../../shared/services/overlay';
import { appPath } from '../../../../shared/utils/app-url';
import { fmtDateInput } from '../../../../shared/utils/time-range';
import { tqlString } from '../../../../shared/utils/traceql';
import { queryForField } from '../../../query/util/query-text';
import { composeFilter } from '../../store/events-filter.util';
import { TopValuesTarget, topValuesQuery } from '../../store/events-top-values.util';
import { EventsTopValuesComponent, TopValuesRange } from '../events-top-values/events-top-values';

export interface PropEntry {
  /** Full dot-path usable in filter expressions, e.g. "Payload.Customer.Id" */
  path: string;
  /** Property key, shown in the table */
  label: string;
  /** Stringified value for scalar props; empty for structured (object/array) props */
  value: string;
  /** Raw value — passed to the inline JSON viewer when {@link isStructured} is true */
  raw: unknown;
  /** True when the value is a non-empty object/array (rendered as an expandable JSON viewer) */
  isStructured: boolean;
  /** The JSON or XML document the text is, when it is one */
  doc?: PropDocument | null;
  /** For the menu of a node inside a document: what writes its conditions; null when no filter reaches it */
  node?: DocTarget | null;
}

function formatInline(v: unknown): string {
  if (v === null || v === undefined) return 'null';
  if (Array.isArray(v))               return JSON.stringify(v);
  if (typeof v === 'object')          return JSON.stringify(v);
  return String(v);
}

/** Full, human-readable value for the "view full value" modal — raw string for
 *  scalars, pretty-printed JSON for objects/arrays. */
function formatFullValue(v: unknown): string {
  if (v === null || v === undefined) return 'null';
  if (typeof v === 'string')  return v;
  if (typeof v === 'object')  { try { return JSON.stringify(v, null, 2); } catch { return String(v); } }
  return String(v);
}

/** Top-level keys promoted to dedicated rows in the detail panel — skip in the generic props list. */
const PROMOTED_KEYS = new Set(['@tr', '@sp']);

/**
 * Property keys that may hold a COPY of the event's service: an older server stored OTLP events
 * with the service repeated as a `service.name` property, and a client that predates `@service`
 * may have sent it as a property of that name. Hidden only when the value IS the header's — on
 * a current event such a property is never a copy (a record attribute, a later duplicate, a
 * non-string value), and hiding it would lose it.
 */
const SERVICE_COPY_KEYS = new Set(['@service', 'service.name']);

/**
 * Builds the flat top-level property list. Scalar values become text rows;
 * non-empty objects/arrays become a single structured row rendered by the
 * inline JSON viewer (Seq/Datalust-style — collapsed to one line, expandable).
 * Nesting is handled by the viewer itself, so values are no longer flattened
 * into many indented rows. `service` is the event's header service, whose copies are skipped.
 */
export function buildProps(obj: Record<string, unknown>, service?: string): PropEntry[] {
  const out: PropEntry[] = [];
  for (const [k, v] of Object.entries(obj)) {
    if (PROMOTED_KEYS.has(k)) continue;
    if (SERVICE_COPY_KEYS.has(k) && service !== undefined && v === service) continue;
    const structured = v !== null && typeof v === 'object' && Object.keys(v as object).length > 0;
    const path = jvJoinKey('', k);
    out.push({
      path,
      label: k,
      value: structured ? '' : formatInline(v),
      raw: v,
      isStructured: structured,
      doc: propDocument(v, path),
    });
  }
  return out;
}

/**
 * CLEF-style flat view of an event for the JSON tab: header fields and user properties at one
 * level, as the filter language addresses them. `@service` there IS the header field, so it is
 * written before the properties — for its place among the header fields — and again after them,
 * so a property of the same name (from a client that sent `@service` before it was a header key)
 * cannot replace it.
 */
export function buildClefView(ev: EventDto): Record<string, unknown> {
  const view: Record<string, unknown> = {};
  if (ev['@t']  !== undefined) view['@t']  = ev['@t'];
  if (ev['@l']  !== undefined) view['@l']  = ev['@l'];
  if (ev['@mt'] !== undefined) view['@mt'] = ev['@mt'];
  if (ev['@x']  !== undefined) view['@x']  = ev['@x'];
  if (ev['@tr'] !== undefined) view['@tr'] = ev['@tr'];
  if (ev['@sp'] !== undefined) view['@sp'] = ev['@sp'];
  const service = ev['@service'];
  if (service !== undefined) view['@service'] = service;
  Object.assign(view, ev.props ?? {});
  if (service !== undefined) view['@service'] = service;
  return view;
}

/** Property keys that name the machine the event came from, in the order they are tried. */
const MACHINE_KEYS = ['MachineName', 'machine.name', 'host.name', 'HostName', 'hostname', 'host'];

/**
 * How many rows of the JSON tab a search term lights: a key or a leaf value containing it, as
 * the viewer highlights them (json-viewer.ts, rowMatches). The phone's JSON toolbar shows it.
 */
export function countJsonHits(value: unknown, term: string): number {
  const q = term.trim().toLowerCase();
  if (!q) return 0;
  let hits = 0;
  const leafText = (v: unknown): string =>
    v === null || v === undefined ? 'null' : typeof v === 'string' ? `"${v}"` : String(v);
  const visit = (v: unknown, inArray: boolean, key: string | null): void => {
    const isContainer = v !== null && typeof v === 'object' && Object.keys(v as object).length > 0;
    const keyHit = key !== null && !inArray && key.toLowerCase().includes(q);
    if (!isContainer) {
      if (keyHit || leafText(v).toLowerCase().includes(q)) hits++;
      return;
    }
    if (keyHit) hits++;
    const arr = Array.isArray(v);
    for (const [k, child] of Object.entries(v as Record<string, unknown>)) visit(child, arr, k);
  };
  visit(value, false, null);
  return hits;
}

function wfFmtMs(ms: number): string {
  if (ms < 0.001) return `${(ms * 1_000_000).toFixed(0)}ns`;
  if (ms < 1)     return `${(ms * 1_000).toFixed(0)}µs`;
  if (ms < 1_000) return `${ms.toFixed(2)}ms`;
  return `${(ms / 1_000).toFixed(3)}s`;
}

/**
 * Side-drawer detail view for a single selected event. Renders the tabbed panel
 * (Overview / Rendered Message / JSON / Trace waterfall / Metrics), the exception
 * block and the shared property/timestamp context menu. The collapsed log row is
 * a separate component; this one takes the already-selected event as a required
 * input and shows one event at a time.
 *
 * <p>On a phone ({@link phone}; design canvas, "Телефон — событие") the Logs page shows it as a
 * layer over the list, and it grows a 48px header — back, the level and service, the time and
 * machine, copy and close — over an unclamped message, scrolling tabs and rows a finger can hit.
 * On a touch screen ({@link touch}) the property menu and the facts' menus open as bottom sheets
 * instead of overlays anchored to a cursor. Both are inputs, not media queries: the Traces page
 * shows this component in a modal and keeps the drawer's layout there.</p>
 */
@Component({
  selector: 'app-event-detail',
  imports: [
    LucideAngularModule, NgTemplateOutlet, DatePipe, JsonViewerComponent, MetricSparkComponent,
    ModalComponent, PropertyMenuComponent, BottomSheetComponent, EventsTopValuesComponent, DocumentViewComponent,
    ReadAgainComponent,
  ],
  providers: [JsonViewerActions],
  templateUrl: './event-detail.html',
  // The phone and touch layers in a second stylesheet: the component-style budget is per
  // stylesheet, and the drawer's own was already over its warning line.
  styleUrls: ['./event-detail.scss', './event-detail.responsive.scss'],
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '[class.phone]': 'phone()',
    '[class.touch]': 'touch()',
  },
})
export class EventDetailComponent {
  // ── Inputs / outputs ──────────────────────────────────────────────────
  event = input.required<EventDto>();
  /** Current CLEF filter — lets the property menu compose And/Or expressions. */
  currentFilter = input<string>('');
  /** The phone's layer: its own header, no clamp on the message, rows of a finger's height. */
  phone = input<boolean>(false);
  /** A touch screen: action sheets in place of the cursor-anchored menus. */
  touch = input<boolean>(false);
  filterSelected = output<string>();
  seekRequested  = output<{ from: Date; to: Date }>();
  /** Offers "Surrounding events" in the Timestamp menu. Off where the host has no list to show them in. */
  surrounding = input<boolean>(false);
  /** "Surrounding events" was picked for this event. */
  surroundingRequested = output<void>();
  /**
   * Offers "Top values" in the property menus and the Service menu: the host's range, read when
   * the count is asked. Null where the host has no list whose events to count.
   */
  topValuesRange = input<TopValuesRange | null>(null);
  /** Bind a timestamp to one side of the parent time-range inputs. */
  timeRangeBound = output<{ side: 'from' | 'to'; date: Date }>();
  /** Header close button — the parent hides the drawer. */
  closed = output<void>();

  private api  = inject(ApiService);
  private auth = inject(AuthService);

  /** Traces are for those who may open the Traces page: for anyone else there is no tab of the trace here, no request, and no way to that page. */
  readonly canReadTraces = computed(() => this.auth.can(ViewPermission.Traces));
  /** Metrics likewise: the tab of them asks the metric store. */
  readonly canReadMetrics = computed(() => this.auth.can(ViewPermission.Metrics));

  // ── Local state ───────────────────────────────────────────────────────
  detailTab  = signal<'overview' | 'message' | 'json' | 'exception' | 'trace' | 'metrics'>('overview');
  jsonSearch = signal('');
  /** Why the export of this event failed; another event starts without it. */
  exportError = linkedSignal<string, string | null>({ source: () => this.event().id, computation: () => null });
  /** Full rendered-message modal (the hero clamps to 2 lines). */
  messageModalOpen = signal(false);
  /** Full property-value modal (opened from the property menu — for one-line-clamped props). */
  valueModalOpen = signal(false);
  valueModal = signal<{ path: string; text: string } | null>(null);
  menuType  = signal<'timestamp' | 'service' | 'level' | 'traceId' | 'spanId' | null>(null);
  menuPos   = signal({ x: 0, y: 0 });
  /** Shared property menu for a scalar top-level property (same menu the Traces page uses). */
  propMenu = signal<{ entry: PropEntry } | null>(null);
  /**
   * The property whose most frequent values are shown: in place of the Overview, or on a touch
   * screen in a sheet over the event (design canvas, "LogsNext-top-values", "LogsNext-groups-phone").
   */
  topValues = signal<TopValuesTarget | null>(null);
  /** Whether the menus offer it: the host gave a range, and the page's filter is one a count can be asked of. */
  canTopValues = computed(() => this.topValuesRange() !== null && topValuesQuery(this.currentFilter(), '@service') !== null);

  // ── Trace waterfall state ─────────────────────────────────────────────
  readonly traceSpans        = signal<SpanDto[]>([]);
  readonly traceSpansLoading = signal(false);
  /** Why the trace may have spans that are not shown; null — it was read whole. */
  readonly traceGap          = signal<TraceGap | null>(null);
  /** There are no spans to show because the read failed, not because the trace has none. */
  readonly traceUnread       = signal(false);
  /** Counts the answers: the same words after another read are said to a screen reader again. */
  readonly traceAnswers      = signal(0);
  readonly gapNote           = gapNote;
  readonly noSpansGapNote    = noSpansGapNote;
  readonly selectedWfSpan    = signal<SpanDto | null>(null);
  readonly lastFetchedTid    = signal('');
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  private traceSubRef?: any;

  /** Key of the copy button showing the "copied" confirmation, null otherwise. */
  copiedKey = signal<string | null>(null);
  private copiedTimer?: ReturnType<typeof setTimeout>;

  // ── Correlated metrics state ──────────────────────────────────────────
  readonly metricSeries      = signal<{ name: string; series: MetricSeriesDto[] }[]>([]);
  readonly metricsLoading    = signal(false);
  private lastFetchedMetricId = '';
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  private metricsSubRef?: any;

  private sanitizer = inject(DomSanitizer);
  private prefs = inject(UserPreferencesService);
  private vcr = inject(ViewContainerRef);
  private jvActions = inject(JsonViewerActions);
  private contextMenu = inject(ContextMenuService);
  private menuRef?: OverlayPanelRef;
  /** The ⋮ button the open menu belongs to; unset for a menu opened at a click point. */
  private menuOrigin?: Element;
  ctxMenuTpl = viewChild<TemplateRef<unknown>>('ctxMenuTpl');
  /** The property menu's overlay and the ⋮ button it belongs to — see {@link propMenu}. */
  private propMenuRef?: OverlayPanelRef;
  private propMenuOrigin?: Element;
  /** Where the property menu goes when it has no button to anchor to. */
  private propMenuPoint = { x: 0, y: 0 };
  propMenuTpl = viewChild<TemplateRef<unknown>>('propMenuTpl');

  constructor() {
    // A menu button inside a JSON viewer — a nested value in the Properties list, or a node of
    // the JSON tab — opens the same shared property menu as a top-level property. A node that
    // is an object or array is a container: its condition is has(path), not an equality.
    this.jvActions.menu.pipe(takeUntilDestroyed()).subscribe(req => this.openPropMenuFor({
      path: req.path,
      label: req.path,
      value: req.isContainer && !req.doc ? '' : formatInline(req.rawValue),
      raw: req.rawValue,
      isStructured: req.isContainer && !req.doc,
      node: req.doc?.target,
    }, req.origin, req.x, req.y));
    this.jvActions.full.pipe(takeUntilDestroyed()).subscribe(document => {
      this.valueModal.set(document);
      this.valueModalOpen.set(true);
    });

    // The detail now shows one event at a time via a required input. Reset all
    // local UI state (tab, open menu, fetched-trace/metric caches) whenever the
    // bound event changes so state from a previous selection does not leak.
    effect(() => {
      this.event(); // track input identity
      untracked(() => {
        this.traceSubRef?.unsubscribe();
        this.metricsSubRef?.unsubscribe();
        this.menuType.set(null);
        this.propMenu.set(null);
        this.topValues.set(null);
        this.jsonSearch.set('');
        this.messageModalOpen.set(false);
        this.valueModalOpen.set(false);
        this.valueModal.set(null);
        this.openFirstTab();
        this.lastFetchedTid.set('');
        this.traceSpans.set([]);
        this.traceGap.set(null);
        this.traceSpansLoading.set(false);
        this.selectedWfSpan.set(null);
        this.lastFetchedMetricId = '';
        this.metricSeries.set([]);
        this.metricsLoading.set(false);
      });
    });

    // A scope may be taken away while its tab is open.
    effect(() => {
      const tab = this.detailTab();
      if (tab === 'trace' && !this.canReadTraces() || tab === 'metrics' && !this.canReadMetrics()) untracked(() => this.openFirstTab());
    });

    // Fetch trace spans lazily when the Trace tab is first opened.
    effect(() => {
      const tab = this.detailTab();
      const tid = this.traceId();
      if (tab !== 'trace' || !tid) return;
      if (this.lastFetchedTid() === tid) return;

      untracked(() => {
        this.lastFetchedTid.set(tid);
        this.traceSpans.set([]);
        this.traceGap.set(null);
        this.selectedWfSpan.set(null);
        this.readTrace(tid);
      });
    });

    // Fetch correlated metrics when the Metrics tab is first opened.
    effect(() => {
      const tab     = this.detailTab();
      const eventId = this.event().id;
      if (tab !== 'metrics') return;
      if (this.lastFetchedMetricId === eventId) return;

      const numericKeys = Object.entries(this.event().props ?? {})
        .filter(([, v]) => typeof v === 'number')
        .map(([k]) => k);

      untracked(() => {
        this.metricsSubRef?.unsubscribe();
        this.lastFetchedMetricId = eventId;
        this.metricsLoading.set(true);
        this.metricSeries.set([]);

        if (!numericKeys.length) { this.metricsLoading.set(false); return; }

        const ts   = new Date(this.event()['@t']).getTime();
        const from = new Date(ts - 10 * 60_000).toISOString();
        const to   = new Date(ts + 10 * 60_000).toISOString();

        this.metricsSubRef = this.api.getMetricNames().pipe(
          switchMap(names => {
            const matching = numericKeys.filter(k => names.includes(k));
            if (!matching.length) return of([] as { name: string; series: MetricSeriesDto[] }[]);
            return forkJoin(
              Object.fromEntries(
                matching.map(k => [k, this.api.queryMetric(k, from, to).pipe(catchError(() => of([])))])
              )
            ).pipe(
              map(res => Object.entries(res).map(([name, series]) => ({ name, series: series as MetricSeriesDto[] })))
            );
          }),
          catchError(() => of([] as { name: string; series: MetricSeriesDto[] }[])),
        ).subscribe({
          next:  entries => { this.metricSeries.set(entries); this.metricsLoading.set(false); },
          error: ()       => this.metricsLoading.set(false),
        });
      });
    });

    // Render the context menu through the ContextMenuService (CDK overlay) so it
    // escapes any transformed ancestor (where `position: fixed` would otherwise
    // anchor to the transformed container). menuType/menuPos stay the single
    // source of truth; document click/keydown drive close via onCloseMenu, so the
    // service's own auto-close is left off.
    effect(() => {
      const type = this.menuType();
      const pos  = this.menuPos();
      const tpl  = this.ctxMenuTpl();
      // On a touch screen the same template is shown in a sheet (event-detail.html), not here.
      const sheet = this.touch();
      untracked(() => {
        if (type && tpl && !sheet) {
          this.menuRef = this.contextMenu.open({
            template: tpl,
            viewContainerRef: this.vcr,
            origin: this.menuOrigin,
            x: pos.x,
            y: pos.y,
            panelClass: 'ctx-menu-overlay',
            closeOnOutside: false,
            closeOnEscape: false,
          });
        } else {
          this.menuRef?.close();
          this.menuRef = undefined;
        }
      });
    });

    // The property menu goes through the same overlay, anchored to its ⋮ button. It used to be
    // drawn `position: fixed` at a point the drawer clamped against a guessed height, and near the
    // bottom of the window the rest of the menu was cut off. The overlay places it on its real
    // size: below the button, above it when there is no room, on screen either way.
    effect(() => {
      const m   = this.propMenu();
      const tpl = this.propMenuTpl();
      // On a touch screen the property's actions are a sheet (event-detail.html), not an overlay.
      const sheet = this.touch();
      untracked(() => {
        this.propMenuRef?.close();
        this.propMenuRef = undefined;
        if (m && tpl && !sheet) {
          this.propMenuRef = this.contextMenu.open({
            template: tpl,
            viewContainerRef: this.vcr,
            origin: this.propMenuOrigin,
            x: this.propMenuPoint.x,
            y: this.propMenuPoint.y,
            panelClass: 'ctx-menu-overlay',
            closeOnOutside: false,
            closeOnEscape: false,
          });
        }
      });
    });
  }

  private openFirstTab(): void {
    this.detailTab.set(this.hasException() ? 'exception' : 'overview');
  }

  private readTrace(tid: string): void {
    const before = this.traceSpans();
    this.traceSubRef?.unsubscribe();
    this.traceSpansLoading.set(true);
    this.traceUnread.set(false);
    this.traceSubRef = this.api.getTrace(tid).subscribe({
      next: ({ spans, gap }) => {
        this.traceSpansLoading.set(false);
        this.traceAnswers.update(n => n + 1);
        this.traceGap.set(gap);
        const all = spansAfterReading(spans, gap, before), selected = this.selectedWfSpan()?.spanId;
        this.traceSpans.set(all);
        this.selectedWfSpan.set(all.find(s => s.spanId === selected) ?? null);
      },
      error: () => {
        this.traceSpansLoading.set(false);
        this.traceAnswers.update(n => n + 1);
        this.traceUnread.set(!before.length && !this.traceGap());
      },
    });
  }

  /** The button on a trace that lacks spans for now. */
  readTraceAgain(): void {
    if (!this.traceSpansLoading()) this.readTrace(this.lastFetchedTid());
  }

  ngOnDestroy(): void {
    clearTimeout(this.copiedTimer);
    this.traceSubRef?.unsubscribe();
    this.metricsSubRef?.unsubscribe();
    this.menuRef?.close();
    this.menuRef = undefined;
    this.propMenuRef?.close();
    this.propMenuRef = undefined;
  }

  eventTsMs = computed(() =>
    new Date(this.event()['@t']).getTime()
  );

  // ── Derived ───────────────────────────────────────────────────────────
  levelKey = computed(() => (this.event()['@l'] ?? 'information').toLowerCase());

  /** The row's three-letter badge, for the phone header. */
  levelShort = computed(() => levelShort(this.event()['@l']));

  service = computed(() => this.event()['@service'] ?? '');

  /** The machine the event came from, for the phone header's second line; '' when unnamed. */
  machineName = computed(() => {
    const p = this.event().props ?? {};
    for (const k of MACHINE_KEYS) {
      const v = p[k];
      if (typeof v === 'string' && v) return v;
    }
    return '';
  });

  /** Where "Open in Traces" and the TraceId link go. */
  traceHref = computed(() => {
    const tid = this.traceId();
    return tid ? appPath(`/traces?trace=${encodeURIComponent(tid)}`) : '';
  });

  /** How many rows the JSON tab's search lights (the phone's "N hits"). */
  jsonHits = computed(() => countJsonHits(this.clefView(), this.jsonSearch()));

  /** Stable per-service colour, shared with the list rows / dropdown / waterfall. */
  svcColor = computed(() => serviceColor(this.service()));

  traceId = computed(() =>
    (this.event()['@tr'] as string | undefined) ??
    (this.event().props?.['@tr'] as string | undefined) ??
    ''
  );

  spanId = computed(() =>
    (this.event()['@sp'] as string | undefined) ??
    (this.event().props?.['@sp'] as string | undefined) ??
    ''
  );

  renderedHtml = computed(() =>
    this.sanitizer.bypassSecurityTrustHtml(
      renderMessageHtml(this.event()['@mt'], this.event().props)
    )
  );

  /**
   * CLEF-style flat view of the event: system fields + user props at the same
   * level, matching how the server filter language addresses them.
   * Used by the JSON tab so filter-path expressions are correct (e.g.
   * `Headers.Authorization`, not `props.Headers.Authorization`).
   */
  clefView = computed<Record<string, unknown>>(() => buildClefView(this.event()));

  /**
   * Flat top-level property list:
   *  - Scalar values  → text row { path:'A', label:'A', value:'42', isStructured:false }
   *  - Object/array   → structured row rendered inline by the JSON viewer
   *                     (collapsed to one line, expandable — Seq/Datalust-style)
   */
  allProps = computed(() => buildProps(this.event().props ?? {}, this.event()['@service']));

  hasException  = computed(() => !!this.event()['@x']);

  overviewCustomItems = computed(() => {
    const props = this.event().props ?? {};
    return this.prefs.overviewCustomProps()
      .map(k => ({ key: k, value: props[k] }))
      .filter(it => it.value !== undefined && it.value !== null && String(it.value).length > 0)
      .map(it => ({ key: it.key, value: formatInline(it.value) }));
  });

  metricItems = computed(() => Object.entries(this.event().props ?? {})
    .filter(([, v]) => typeof v === 'number')
    .map(([k, v]) => ({ key: k, value: Number(v).toLocaleString() }))
  );

  parentSpanId = computed(() => {
    const p = this.event().props ?? {};
    return (p['parentSpanId'] as string | undefined) ??
      (p['ParentSpanId'] as string | undefined) ??
      (p['parent_span_id'] as string | undefined) ??
      '';
  });

  /** Duration of this span in milliseconds, null if not available. */
  traceDuration = computed<number | null>(() => {
    const p = this.event().props ?? {};
    for (const k of ['durationMs', 'DurationMs', 'duration', 'Duration', 'elapsedMs', 'ElapsedMs', 'elapsed', 'Elapsed']) {
      const v = p[k];
      if (typeof v === 'number' && Number.isFinite(v)) return v;
      if (typeof v === 'string') { const n = parseFloat(v); if (!isNaN(n)) return n; }
    }
    return null;
  });

  traceDurationLabel = computed(() => {
    const ms = this.traceDuration();
    if (ms === null) return '';
    if (ms >= 1000) return `${(ms / 1000).toFixed(2)} s`;
    if (ms >= 0.1) return `${Math.round(ms)} ms`;
    return `${(ms * 1000).toFixed(0)} µs`;
  });

  traceparent = computed(() => {
    const tid = this.traceId().replace(/-/g, '');
    const sid = this.spanId().replace(/-/g, '');
    if (!tid || !sid) return '';
    return `00-${tid.padStart(32, '0')}-${sid.padStart(16, '0')}-01`;
  });

  httpInfo = computed(() => {
    const p = this.event().props ?? {};
    const method = String(p['http.method'] ?? p['http.request.method'] ?? '');
    const status = String(p['http.status_code'] ?? p['http.response.status_code'] ?? p['statusCode'] ?? '');
    const url = String(p['http.url'] ?? p['http.target'] ?? p['http.route'] ?? '');
    return { method, status, url };
  });

  /** All OTel-convention attributes: http.*, db.*, span.*, otel.*, trace.*, rpc.*, messaging.*, plus common trace IDs. */
  otelAttrs = computed(() => {
    const prefixes = ['http.', 'db.', 'span.', 'otel.', 'trace.', 'rpc.', 'messaging.', 'enduser.', 'net.', 'peer.', 'exception.'];
    const exact = new Set(['trace_id', 'span_id', 'parent_span_id', 'parentSpanId', 'ParentSpanId']);
    return Object.entries(this.event().props ?? {})
      .filter(([k]) => prefixes.some(p => k.startsWith(p)) || exact.has(k))
      .map(([k, v]) => ({ key: k, raw: v, value: formatInline(v) }));
  });

  // ── Trace waterfall computed ──────────────────────────────────────────
  private wfRange = computed<{ minNs: number; totalNs: number }>(() => {
    const spans = this.traceSpans();
    if (!spans.length) return { minNs: 0, totalNs: 1 };
    let minNs = spans[0].startTimeUnixNano;
    let maxEnd = spans[0].startTimeUnixNano + spans[0].durationNanos;
    for (const s of spans) {
      if (s.startTimeUnixNano < minNs) minNs = s.startTimeUnixNano;
      const end = s.startTimeUnixNano + s.durationNanos;
      if (end > maxEnd) maxEnd = end;
    }
    return { minNs, totalNs: Math.max(1, maxEnd - minNs) };
  });

  private wfDepthMap = computed(() => {
    const spans = this.traceSpans();
    const byId  = new Map(spans.map(s => [s.spanId, s]));
    const map   = new Map<string, number>();
    for (const span of spans) {
      let depth = 0, cur: SpanDto | undefined = span;
      while (cur?.parentSpanId && !/^0+$/.test(cur.parentSpanId)) {
        cur = byId.get(cur.parentSpanId);
        if (++depth > 20) break;
      }
      map.set(span.spanId, depth);
    }
    return map;
  });

  wfTicks = computed(() => {
    const { totalNs } = this.wfRange();
    const totalMs = totalNs / 1_000_000;
    return Array.from({ length: 5 }, (_, i) => ({
      pct:   (i / 4) * 100,
      label: wfFmtMs(totalMs * i / 4),
    }));
  });

  selectedWfSpanTags = computed(() => {
    const span = this.selectedWfSpan();
    if (!span?.attributes) return [];
    return Object.entries(span.attributes).map(([k, v]) => ({ k, v }));
  });

  wfLeft(span: SpanDto): number {
    const { minNs, totalNs } = this.wfRange();
    return ((span.startTimeUnixNano - minNs) / totalNs) * 100;
  }

  wfWidth(span: SpanDto): number {
    const { totalNs } = this.wfRange();
    return Math.max(0.3, (span.durationNanos / totalNs) * 100);
  }

  wfDepth(span: SpanDto): number {
    return this.wfDepthMap().get(span.spanId) ?? 0;
  }

  wfSvcColor(name: string): string {
    return serviceColor(name);
  }

  wfFmt(nanos: number): string { return wfFmtMs(nanos / 1_000_000); }

  selectWfSpan(span: SpanDto): void {
    this.selectedWfSpan.update(s => s?.spanId === span.spanId ? null : span);
  }

  async copyValueModal(): Promise<void> {
    const v = this.valueModal();
    if (!v) return;
    await copyToClipboard(v.text);
    this.flashCopied('jv-value');
  }

  /**
   * Opens a fact's action menu (service / level / timestamp / trace / span),
   * anchored below the leading ⋮ button that triggered it.
   */
  openMenu(e: MouseEvent, type: 'timestamp' | 'service' | 'level' | 'traceId' | 'spanId'): void {
    e.preventDefault();
    e.stopPropagation();
    // One menu at a time: the overlay service keeps one, so the other's state must go with it.
    this.propMenu.set(null);
    this.positionMenu(e.currentTarget as HTMLElement);
    this.menuType.set(type);
  }

  /** Opens the shared filter/copy menu for a top-level property, anchored to its ⋮ button. */
  openPropMenu(e: MouseEvent, kv: PropEntry): void {
    e.preventDefault();
    e.stopPropagation();
    const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
    this.openPropMenuFor(kv, e.currentTarget as Element, r.left, r.bottom + 4);
  }

  /**
   * The one way a property menu opens — top-level or nested, value or object/array — so every
   * one of them is the shared menu the Traces page uses too. One menu at a time: the overlay
   * service keeps one, so the facts' menu state goes with it.
   */
  private openPropMenuFor(entry: PropEntry, origin: Element | undefined, x: number, y: number): void {
    this.menuType.set(null);
    this.propMenuOrigin = origin;
    this.propMenuPoint = { x, y };
    this.propMenu.set({ entry });
  }

  // ── Shared property menu → CLEF filter composition ─────────────────────────

  /** Epoch ms when the active property's value is an ISO date, else null. */
  propSeekMs = computed<number | null>(() => {
    const v = this.propMenu()?.entry.value;
    if (!v || !/^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}/.test(v)) return null;
    const ms = Date.parse(v);
    return isNaN(ms) ? null : ms;
  });

  /** Seek the parent time range to this date-valued property ± N seconds. */
  propSeek(seconds: number): void {
    const ms = this.propSeekMs();
    if (ms == null) return;
    this.seekRequested.emit({
      from: new Date(ms - seconds * 1000),
      to:   new Date(ms + seconds * 1000),
    });
    this.propMenu.set(null);
  }

  /**
   * The property's condition: `path = value` / `path <> value` for a value; for an object or
   * array, which no literal can equal, `has(path)` / `not has(path)`. A node of a document
   * writes its own; '' for one no filter reaches.
   */
  private propPredicate(neq: boolean): string {
    const m = this.propMenu();
    if (!m || m.entry.node === null) return '';
    if (m.entry.node) return m.entry.node.condition(neq);
    if (m.entry.isStructured) return `${neq ? 'not ' : ''}has(${m.entry.path})`;
    return `${m.entry.path} ${neq ? '<>' : '='} ${jvLiteral(m.entry.raw)}`;
  }

  /** The sheet's captions: what "Filter by this value" and "Exclude this value" would run. */
  propCondition = computed(() => this.propPredicate(false));
  propExclusion = computed(() => this.propPredicate(true));

  /** An object or array in one line, for the sheet's head. */
  formatInlineValue(v: unknown): string {
    return formatInline(v);
  }

  /** The ⋮ of the phone's rows; the drawer's rows keep their filter glyph. */
  menuIcon = computed(() => this.phone() ? 'ellipsis-vertical' : 'list-filter');

  /** The value's condition asked of any element: its path with every array index as `[%]`, or
   *  what a node of a document writes for the element that repeats. Null when nothing repeats,
   *  and for an object / array, which has no equality to ask of each element. */
  private anyPredicate(neq: boolean): string | null {
    const m = this.propMenu();
    if (!m || m.entry.isStructured) return null;
    if (m.entry.node !== undefined) return m.entry.node?.any?.(neq) ?? null;
    const wild = jvWildcard(m.entry.path);
    return wild && `${wild} ${neq ? '<>' : '='} ${jvLiteral(m.entry.raw)}`;
  }
  propWildcard = computed(() => this.anyPredicate(false));

  /** Whether the menu may offer the whole traces of the value: this event has one, and the value a condition. */
  propTraceable = computed(() => !!this.traceId() && !!this.propCondition());

  /** Replace the query with every event of the traces that have an event with this value. */
  propWholeTraces(): void {
    const pred = this.propPredicate(false);
    if (pred) this.filterSelected.emit(`@tr in (select @tr where ${pred})`);
    this.propMenu.set(null);
  }

  /** Replace the query with the value's condition asked of any element: `items[%].id = 5`. */
  propAnyElement(neq: boolean): void {
    const pred = this.anyPredicate(neq);
    if (pred) this.filterSelected.emit(pred);
    this.propMenu.set(null);
  }

  /**
   * The Query page with the property as a column, of the events that have it: what its values are is
   * asked there, not which event has this one. The window is the page's own while the event is in it.
   */
  propOpenInQuery(): void {
    const m = this.propMenu();
    this.propMenu.set(null);
    if (!m || m.entry.node === null) return;
    const at     = Date.parse(this.event()['@t']);
    const halfDay = 12 * 3_600_000;
    const params = new URLSearchParams({ q: queryForField(m.entry.node?.expr ?? m.entry.path, m.entry.label) });
    if (Date.now() - at > 2 * halfDay) {
      params.set('preset', 'custom');
      params.set('from', fmtDateInput(new Date(at - halfDay)));
      params.set('to',   fmtDateInput(new Date(at + halfDay)));
    }
    window.open(appPath(`/query?${params}`), '_blank');
  }

  /** Opens the full-value modal for the active scalar property — the row clamps
   *  to one line, so this is the way to read a long value in full. */
  propViewValue(): void {
    const m = this.propMenu();
    if (!m) return;
    this.valueModal.set({ path: m.entry.path, text: formatFullValue(m.entry.raw) });
    this.valueModalOpen.set(true);
    this.propMenu.set(null);
  }

  /** A value as shown; an object or array as its JSON. */
  async propCopyValue(): Promise<void> {
    const m = this.propMenu();
    if (m) await copyToClipboard(m.entry.isStructured ? formatInline(m.entry.raw) : m.entry.value);
    this.propMenu.set(null);
  }

  async propCopyKey(): Promise<void> {
    const m = this.propMenu();
    if (m) await copyToClipboard(m.entry.label);
    this.propMenu.set(null);
  }

  /** Copies `key (=|≠) value` — the predicate Search would run — for pasting into a query. */
  async propCopyCondition(neq: boolean): Promise<void> {
    const pred = this.propPredicate(neq);
    if (pred) await copyToClipboard(pred);
    this.propMenu.set(null);
  }

  /** Replace the query with this single predicate. */
  propSearch(neq: boolean): void {
    const pred = this.propPredicate(neq);
    if (pred) { this.filterSelected.emit(pred); }
    this.propMenu.set(null);
  }

  /** Append this predicate to the current filter with `and` / `or`. */
  propCompose(joiner: 'and' | 'or', neq: boolean): void {
    const pred = this.propPredicate(neq);
    if (!pred) { this.propMenu.set(null); return; }
    this.filterSelected.emit(composeFilter(this.currentFilter(), joiner, pred));
    this.propMenu.set(null);
  }

  /**
   * Whether the menu offers "Top values": for a value of a property. An object or a list has no
   * value to count, and a node of a JSON or XML document is not counted yet.
   */
  propCountable = computed(() => {
    const m = this.propMenu();
    return !!m && this.canTopValues() && !m.entry.isStructured && m.entry.node === undefined;
  });

  /** "Top values" of the property the menu is open on. */
  propTopValues(): void {
    const m = this.propMenu();
    if (m && this.propCountable()) this.openTopValues({ path: m.entry.path, label: m.entry.label });
  }

  /** "Top values" of the Service menu: the services of the filter's events. */
  serviceTopValues(): void {
    this.openTopValues({ path: '@service', label: 'Service' });
  }

  /** One menu's item either way: the menu goes, and the view takes the Overview's place — or, on a touch screen, a sheet. */
  private openTopValues(target: TopValuesTarget): void {
    this.propMenu.set(null);
    this.menuType.set(null);
    this.topValues.set(target);
    if (!this.touch()) this.detailTab.set('overview');
  }

  /** A row's `=` or `≠`, or "Open as table": the page's to run. The sheet goes; the drawer's view stays for the new filter. */
  onTopValuesFilter(filter: string): void {
    if (this.touch()) this.topValues.set(null);
    this.filterSelected.emit(filter);
  }

  /**
   * Whether traces may be looked for by it: not by an object or a node of a document, which no condition over spans
   * reaches, and only by those who may read traces.
   */
  propInTraces = computed(() => {
    const entry = this.propMenu()?.entry;
    return !!entry && !entry.isStructured && entry.node === undefined && this.canReadTraces();
  });

  /** Cross-signal jump: open the Traces page filtered by this attribute. */
  propFindInTraces(): void {
    const m = this.propMenu();
    if (!m) return;
    this.propMenu.set(null);
    const v = /^-?\d+(\.\d+)?$/.test(m.entry.value) ? m.entry.value : tqlString(m.entry.value);
    window.open(appPath(`/traces?ql=${encodeURIComponent(`{ .${m.entry.label} = ${v} }`)}`), '_blank');
  }

  /**
   * Anchors the context menu to its ⋮ button. The overlay places it below the button, above it
   * when there is no room below, and on screen either way — on the menu's real size, where this
   * used to clamp against a guessed 240 × 340 and let a taller menu run off the window.
   */
  private positionMenu(el: HTMLElement): void {
    this.menuOrigin = el;
    const r = el.getBoundingClientRect();
    this.menuPos.set({ x: r.left, y: r.bottom + 4 });
  }

  @HostListener('document:click')
  @HostListener('document:keydown', ['$event'])
  onCloseMenu(e?: Event): void {
    // Escape is owned by onEscape below (it also closes the modals / the drawer).
    if ((e as KeyboardEvent | undefined)?.key === 'Escape') return;
    if (this.menuType()) this.menuType.set(null);
    if (this.propMenu()) this.propMenu.set(null);
  }

  /** Both sheets close themselves through this; a tap inside a sheet does not reach the document. */
  closeSheets(): void {
    this.menuType.set(null);
    this.propMenu.set(null);
  }

  /**
   * Escape closes the innermost open layer: context menu → modal → the top values → the drawer itself.
   * Ignores an already-consumed key (e.g. the filter autocomplete calls preventDefault
   * on Escape) so one press never collapses two layers at once.
   */
  @HostListener('document:keydown.escape', ['$event'])
  onEscape(e: Event): void {
    if (e.defaultPrevented) return;
    // Taken, so the sheets' own Escape (bottom-sheet.ts) does not close a second layer.
    e.preventDefault();
    if (this.propMenu())          { this.propMenu.set(null);          return; }
    if (this.menuType())          { this.menuType.set(null);          return; }
    if (this.valueModalOpen())    { this.valueModalOpen.set(false);   return; }
    if (this.messageModalOpen())  { this.messageModalOpen.set(false); return; }
    if (this.topValues())         { this.topValues.set(null);         return; }
    this.closed.emit();
  }

  // ── Context menu actions ──────────────────────────────────────────────
  findFrom(): void {
    this.seekRequested.emit({ from: new Date(this.event()['@t']), to: new Date() });
    this.menuType.set(null);
  }

  findTo(): void {
    this.seekRequested.emit({ from: new Date(0), to: new Date(this.event()['@t']) });
    this.menuType.set(null);
  }

  lookAround(): void {
    this.surroundingRequested.emit();
    this.menuType.set(null);
  }

  seek(seconds: number): void {
    const ms = new Date(this.event()['@t']).getTime();
    this.seekRequested.emit({
      from: new Date(ms - seconds * 1000),
      to:   new Date(ms + seconds * 1000),
    });
    this.menuType.set(null);
  }

  // ── Service row actions ──────────────────────────────────────────────
  async copyService(): Promise<void> {
    await copyToClipboard(this.service());
    this.menuType.set(null);
    this.flashCopied('service');
  }

  filterService(): void {
    const svc = this.service();
    if (!svc) return;
    this.filterSelected.emit(`@service = ${jvLiteral(svc)}`);
    this.menuType.set(null);
  }

  excludeService(): void {
    const svc = this.service();
    if (!svc) return;
    this.filterSelected.emit(`@service <> ${jvLiteral(svc)}`);
    this.menuType.set(null);
  }

  // ── TraceId / SpanId row actions ──────────────────────────────────────
  async copyTraceId(): Promise<void> {
    await this.copyText(this.traceId(), 'traceId');
    this.menuType.set(null);
  }

  async copySpanId(): Promise<void> {
    await this.copyText(this.spanId(), 'spanId');
    this.menuType.set(null);
  }

  openTraceExternal(): void {
    const tid = this.traceId();
    if (!tid) return;
    window.open(appPath(`/traces?trace=${encodeURIComponent(tid)}`), '_blank');
    this.menuType.set(null);
  }

  // ── Timestamp row actions ───────────────────────────────────────────
  timestampIso(): string {
    return new Date(this.event()['@t']).toISOString();
  }

  async copyTimestampIso(): Promise<void> {
    await copyToClipboard(this.timestampIso());
    this.menuType.set(null);
    this.flashCopied('ts-iso');
  }

  setRangeStart(): void {
    this.timeRangeBound.emit({ side: 'from', date: new Date(this.event()['@t']) });
    this.menuType.set(null);
  }

  setRangeEnd(): void {
    this.timeRangeBound.emit({ side: 'to', date: new Date(this.event()['@t']) });
    this.menuType.set(null);
  }

  /** Show all events after this timestamp (to now). */
  findEventsAfter(): void {
    this.findFrom();
  }

  /** Show all events up to this timestamp (from epoch). */
  findEventsBefore(): void {
    this.findTo();
  }

  filterLevel(): void {
    this.filterSelected.emit(`@l = '${this.event()['@l']}'`);
    this.menuType.set(null);
  }

  excludeLevel(): void {
    this.filterSelected.emit(`@l <> '${this.event()['@l']}'`);
    this.menuType.set(null);
  }

  async copyMessage(): Promise<void> {
    const tmp = document.createElement('div');
    tmp.innerHTML = this.renderedHtml() as string;
    await copyToClipboard(tmp.textContent ?? '');
    this.menuType.set(null);
    this.flashCopied('message');
  }

  /** Download this one event as JSON. */
  exportEvent(): void {
    const { id, '@t': t } = this.event();
    this.exportError.set(null);
    this.api.exportEvents([{ id, t }], 'json').subscribe({
      next: ({ blob }) => downloadBlob(blob, `ameto-${id}.json`),
      // Said of the event it was asked for, not of the one opened since.
      error: (e: Error) => { if (this.event().id === id) this.exportError.set(e.message); },
    });
  }

  async copyText(text: string, key?: string): Promise<void> {
    await copyToClipboard(text);
    this.flashCopied(key ?? text);
  }

  private flashCopied(key: string): void {
    clearTimeout(this.copiedTimer);
    this.copiedKey.set(key);
    this.copiedTimer = setTimeout(() => this.copiedKey.set(null), 1800);
  }

  filterAttr(key: string, raw: unknown): void {
    this.filterSelected.emit(`${key} = ${jvLiteral(raw)}`);
  }
}
