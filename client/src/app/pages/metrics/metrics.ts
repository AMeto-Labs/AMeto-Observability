import { ExpressionComponent } from '../../shared/components/expression';
import {
  Component, signal, computed, effect, inject, viewChild, ElementRef,
  ChangeDetectionStrategy, ChangeDetectorRef, OnInit, OnDestroy,
} from '@angular/core';
import { Router, ActivatedRoute } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import type { Chart as ChartJs } from 'chart.js';
import { loadChart, rootPx } from '../../shared/utils/chart-lazy';
import { format, subHours, formatISO } from 'date-fns';
import { forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { ApiService } from '../../core/services/api.service';
import {
  MetricSeriesDto, MetricCatalogDto, MetricQueryRequest, MetricAggregation,
  HeatmapDto, ExemplarDto, MetricExprOp,
} from '../../core/models/metric.model';
import { TraceRowDto } from '../../core/models/span.model';
import { seriesColor } from '../../shared/utils/series-palette';
import { serviceColor } from '../../shared/utils/service-color';
import { unavailableMessage } from '../../shared/utils/unavailable';
import { HeatmapComponent } from './heatmap/heatmap';
import { SuggestInputDirective } from '../../shared/suggest/suggest-input.directive';
import { SearchHistoryComponent } from '../../shared/components/search-history/search-history';
import { ScopedSearchHistory, SearchHistoryService } from '../../core/services/search-history.service';
import { SearchScope } from '../../core/models/search-history.model';
import { ViewPermission } from '../../core/models/auth.model';
import { AuthService } from '../../core/services/auth.service';
import { groupByParam, parseMetricFilters } from '../../shared/utils/metric-filters';

const PRESETS: readonly [string, number][] = [
  ['15m', 0.25], ['30m', 0.5], ['1h', 1], ['3h', 3], ['6h', 6], ['12h', 12], ['24h', 24],
];
const AGGS: MetricAggregation[] = ['rate', 'increase', 'avg', 'min', 'max', 'last', 'sum', 'quantile'];
const OPS: MetricExprOp[] = ['div', 'mul', 'add', 'sub'];
const NICE_STEPS_SEC = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600];

interface ExprSide { metric: string; agg: MetricAggregation; filters: string; }

/**
 * Metrics — a Grafana-Explore-style single view. The catalog picker drives a query
 * builder (aggregation / quantile / group-by / filters / top-K); the step is derived
 * from the window so the backend only ever returns ~1 point per few pixels (bounded
 * cost, matching the rollup-based storage).
 *
 * Extras for histograms: a bucket heatmap (cell → correlated traces), exemplar dots
 * (dot → the trace that produced it), and an A-op-B expression builder (ratios).
 */
@Component({
  selector: 'app-metrics',
  imports: [ExpressionComponent, FormsModule, LucideAngularModule, HeatmapComponent, SuggestInputDirective, SearchHistoryComponent],
  templateUrl: './metrics.html',
  styleUrl: './metrics.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MetricsComponent implements OnInit, OnDestroy {
  private api            = inject(ApiService);
  private cdr            = inject(ChangeDetectorRef);
  private router         = inject(Router);
  private route          = inject(ActivatedRoute);
  private historyService = inject(SearchHistoryService);
  private auth           = inject(AuthService);
  /** Rules are an admin's to write: the Alert button is theirs. */
  readonly canCreateAlert = this.auth.isAdmin;
  /** Whoever may not read traces sees the same charts; a cell and an exemplar then lead nowhere. */
  readonly canReadTraces = computed(() => this.auth.can(ViewPermission.Traces));
  /** The one place this page names its scope; the template binds [scope]="historyScope",
   *  so the component and the panel cannot quietly disagree. */
  readonly historyScope: SearchScope = 'metrics';
  /** This page's slice of search history — the same cached view <app-search-history>
   *  reads, so a Run/Enter recorded here shows up in the open panel with no reload. */
  private readonly history: ScopedSearchHistory = this.historyService.forScope(this.historyScope);

  private readonly chartCanvas = viewChild<ElementRef<HTMLCanvasElement>>('chartCanvas');
  private chart: ChartJs | null = null;
  /** Monotonic guard: only the newest async draw is allowed to create a chart. */
  private drawSeq = 0;
  private _poll: ReturnType<typeof setInterval> | null = null;
  private _onVisibility = () => { if (!document.hidden) this.runQuery(); };

  readonly presets = PRESETS.map(p => p[0]);
  readonly aggs    = AGGS;
  readonly ops     = OPS;

  // ── State ─────────────────────────────────────────────────────────────────
  catalog     = signal<MetricCatalogDto[]>([]);
  search      = signal('');
  selected    = signal<MetricCatalogDto | null>(null);
  preset      = signal('1h');
  customFrom  = '';
  customTo    = '';
  rangeSec    = signal(3600);
  aggregation = signal<MetricAggregation>('rate');
  quantile    = signal(0.95);
  groupBy     = signal<string[]>([]);
  filtersRaw  = signal('');
  topk        = signal(12);
  series      = signal<MetricSeriesDto[]>([]);
  loading     = signal(false);
  /** The server's sentence when the last query was refused with 503 (the store shut down or loading) — shown instead of "No data". */
  unavailable = signal<string | null>(null);

  // Modes / views
  mode          = signal<'query' | 'expr'>('query');
  viewMode      = signal<'lines' | 'heatmap'>('lines');
  showExemplars = signal(true);
  heatmap       = signal<HeatmapDto | null>(null);
  exemplarCount = signal(0);
  private exemplars: ExemplarDto[] = [];

  // Expression (A op B)
  exprLeft:  ExprSide = { metric: '', agg: 'rate', filters: '' };
  exprRight: ExprSide = { metric: '', agg: 'rate', filters: '' };
  exprOp    = signal<MetricExprOp>('div');
  exprScale = signal(100);

  // Correlation drawer (heatmap cell → traces)
  corrOpen    = signal(false);
  corrLoading = signal(false);
  corrTitle   = signal('');
  corrSub     = signal('');
  corrTraces  = signal<TraceRowDto[]>([]);

  // Search history panel (right-hand, same idea as the Events page's Signals panel).
  historyPanelOpen = signal(false);
  /** Set when a clicked history row names a metric no longer in the catalog; cleared
   *  by any real selection. Surfaced through the "no metric" empty state below —
   *  the closest thing this page has to an error affordance. */
  historyMetricMissing = signal<string | null>(null);

  private pending: { agg: MetricAggregation; q: number; gb: string[]; filters: string } | null = null;

  /** True once loadCatalog's answer (even an empty one) has arrived. */
  private catalogLoaded = false;
  /** A history apply that arrived before the catalog did; replayed when it lands. */
  private pendingHistory: string | null = null;

  filteredCatalog = computed(() => {
    const q = this.search().trim().toLowerCase();
    const c = this.catalog();
    return q ? c.filter(m => m.name.toLowerCase().includes(q)) : c;
  });
  metricNames  = computed(() => this.catalog().map(m => m.name));
  isHistogram  = computed(() => this.selected()?.type === 'Histogram');
  /** Label keys of the selected metric — offered by the filter's Ctrl+Space autocomplete. */
  filterKeys   = computed(() => this.selected()?.labelKeys ?? []);
  scale        = computed(() => this.isHistogram() && this.selected()?.unit === 's' ? 1000 : 1);

  /** Auto step: aim for ~200 points across the window, snapped to a nice value. */
  step    = computed(() => niceStepSec(this.rangeSec()));
  stepStr = computed(() => fmtStep(this.step()));

  constructor() {
    // Redraw the line chart whenever data or the canvas element changes.
    effect(() => {
      const cv   = this.chartCanvas();
      const data = this.series();
      if (cv) void this.draw(cv.nativeElement, data);
    });
  }

  // ── Lifecycle ─────────────────────────────────────────────────────────────
  ngOnInit() {
    this.restoreFromUrl();
    this.loadCatalog();
    this._poll = setInterval(() => { if (!document.hidden) this.runQuery(); }, 30_000);
    document.addEventListener('visibilitychange', this._onVisibility);
  }

  ngOnDestroy() {
    this.chart?.destroy();
    if (this._poll) clearInterval(this._poll);
    document.removeEventListener('visibilitychange', this._onVisibility);
  }

  // ── URL state (deep-link / F5) ────────────────────────────────────────────
  private restoreFromUrl() {
    const q = this.route.snapshot.queryParamMap;
    const range = q.get('range');
    if (range) {
      this.preset.set(range);
      if (range === 'custom') {
        this.customFrom = q.get('cfrom') ?? '';
        this.customTo   = q.get('cto') ?? '';
        // The step follows the range (niceStepSec), so a deep link to a quarter has to set it as
        // applyCustom does; left at the hour's default it asked for a quarter at a 15-second step.
        const fromMs = new Date(this.customFrom).getTime();
        const toMs   = this.customTo ? new Date(this.customTo).getTime() : Date.now();
        if (!isNaN(fromMs) && !isNaN(toMs)) this.rangeSec.set(Math.max(60, (toMs - fromMs) / 1000));
      }
      else this.rangeSec.set(this.hoursOf(range) * 3600);
    }
    if (q.get('metric')) {
      this.pending = {
        agg:     (q.get('agg') as MetricAggregation) || 'rate',
        q:       q.get('q') ? +q.get('q')! : 0.95,
        gb:      groupByParam(q),
        filters: q.get('filters') ?? '',
      };
    }
  }

  private syncUrl() {
    const m = this.selected();
    const inQuery = this.mode() === 'query';
    const qp: Record<string, string | string[] | null> = {
      range:   this.preset() === '1h' ? null : this.preset(),
      cfrom:   this.preset() === 'custom' && this.customFrom ? this.customFrom : null,
      cto:     this.preset() === 'custom' && this.customTo   ? this.customTo   : null,
      metric:  inQuery && m ? m.name : null,
      agg:     inQuery && m ? this.aggregation() : null,
      q:       inQuery && m && this.aggregation() === 'quantile' ? String(this.quantile()) : null,
      // Each key in a 'by' of its own (groupByParam); an address's 'gb' of an earlier build goes.
      by:      inQuery && m && this.groupBy().length ? this.groupBy() : null,
      gb:      null,
      filters: inQuery && m && this.filtersRaw().trim() ? this.filtersRaw().trim() : null,
    };
    this.router.navigate([], {
      relativeTo: this.route, queryParams: qp, queryParamsHandling: 'merge', replaceUrl: true,
    });
  }

  // ── Catalog ───────────────────────────────────────────────────────────────
  private loadCatalog() {
    this.api.getMetricCatalog().pipe(catchError(() => of([] as MetricCatalogDto[]))).subscribe(c => {
      this.catalog.set(c);
      const wanted = this.route.snapshot.queryParamMap.get('metric');
      const now    = Date.now();
      const recent = (m: MetricCatalogDto) => !!m.lastSeenMs && now - m.lastSeenMs < 2 * 3600_000;
      const histByRecent = c.filter(m => m.type === 'Histogram')
                            .sort((a, b) => (b.lastSeenMs || 0) - (a.lastSeenMs || 0));
      const pick = (wanted && c.find(m => m.name === wanted))
        || histByRecent.find(m => /http\.server\.request\.duration/i.test(m.name) && recent(m))
        || histByRecent[0]
        || c[0];
      this.catalogLoaded = true;

      // A history apply beat the catalog here; replay it INSTEAD of auto-picking — the
      // auto-pick below would silently override the user's explicit choice, and judging
      // "metric missing" against a catalog that had not answered yet reported a lie.
      const ph = this.pendingHistory;
      this.pendingHistory = null;
      if (ph) {
        this.applyHistoryQuery(ph);
        this.cdr.markForCheck();
        return;
      }

      if (pick) {
        const p = this.pending;
        this.pending = null;
        this.selected.set(pick);
        this.aggregation.set(p?.agg ?? defaultAgg(pick));
        this.quantile.set(p?.q ?? 0.95);
        this.groupBy.set(p?.gb ?? []);
        this.filtersRaw.set(p?.filters ?? '');
        this.exprLeft.metric  ||= pick.name;
        this.exprRight.metric ||= pick.name;
        this.runQuery();
      }
      this.cdr.markForCheck();
    });
  }

  // ── Selection & controls ──────────────────────────────────────────────────
  selectMetric(m: MetricCatalogDto) {
    if (this.selected()?.name === m.name && this.mode() === 'query') return;
    this.historyMetricMissing.set(null);
    this.mode.set('query');
    this.selected.set(m);
    this.groupBy.set([]);
    this.filtersRaw.set('');
    this.aggregation.set(defaultAgg(m));
    if (m.type !== 'Histogram') this.viewMode.set('lines');
    this.runQuery();
  }

  onAgg(a: MetricAggregation)  { this.aggregation.set(a); this.runQuery(); }
  onQuantile(q: number)        { this.quantile.set(+q);    this.runQuery(); }
  onTopk(n: number)            { this.topk.set(+n);        this.runQuery(); }
  toggleGroupBy(key: string) {
    this.groupBy.update(g => g.includes(key) ? g.filter(k => k !== key) : [...g, key]);
    this.runQuery();
  }

  setMode(m: 'query' | 'expr')       { this.mode.set(m); this.runQuery(); }
  setViewMode(v: 'lines' | 'heatmap') { this.viewMode.set(v); this.runQuery(); }
  toggleExemplars()                   { this.showExemplars.update(x => !x); this.runQuery(); }
  toggleHistoryPanel()                { this.historyPanelOpen.update(v => !v); }

  setPreset(p: string) {
    this.preset.set(p);
    if (p !== 'custom') { this.rangeSec.set(this.hoursOf(p) * 3600); this.syncUrl(); this.runQuery(); }
    else this.syncUrl();
  }
  applyCustom() {
    if (!this.customFrom) return;
    const fromMs = new Date(this.customFrom).getTime();
    const toMs   = this.customTo ? new Date(this.customTo).getTime() : Date.now();
    if (isNaN(fromMs)) return;
    this.rangeSec.set(Math.max(60, (toMs - fromMs) / 1000));
    this.syncUrl();
    this.runQuery();
  }

  resetZoom() { (this.chart as any)?.resetZoom?.(); }

  // ── Query ─────────────────────────────────────────────────────────────────
  runQuery() {
    if (this.mode() === 'expr') { this.runExpr(); return; }
    const m = this.selected();
    if (!m) return;
    this.loading.set(true);
    this.unavailable.set(null);
    this.syncUrl();

    const from = this.fromIso(), to = this.toIso(), step = this.stepStr();
    const filters = parseMetricFilters(this.filtersRaw());
    const histogram = m.type === 'Histogram';
    const noGroup   = this.groupBy().length === 0;

    // Heatmap: histogram + heatmap view + no group-by.
    if (histogram && this.viewMode() === 'heatmap' && noGroup) {
      this.api.getMetricHeatmap(m.name, from, to, step, filters)
        .pipe(catchError(err => this.orEmpty(err, null as unknown as HeatmapDto)))
        .subscribe(h => { this.heatmap.set(h); this.cdr.markForCheck(); });
    } else {
      this.heatmap.set(null);
    }

    // Exemplars: histogram + lines view + toggle on.
    const wantEx = histogram && this.showExemplars() && this.viewMode() === 'lines';
    const ex$ = wantEx
      ? this.api.getMetricExemplars(m.name, from, to, filters, 400).pipe(catchError(() => of([] as ExemplarDto[])))
      : of([] as ExemplarDto[]);

    const req: MetricQueryRequest = {
      metric:      m.name, from, to, step,
      aggregation: this.aggregation(),
      quantile:    this.aggregation() === 'quantile' ? this.quantile() : undefined,
      groupBy:     this.groupBy().length ? this.groupBy() : undefined,
      filters,
      topk:        this.topk(),
    };

    forkJoin({
      series:    this.api.queryMetricAgg(req).pipe(catchError(err => this.orEmpty(err, [] as MetricSeriesDto[]))),
      exemplars: ex$,
    }).subscribe(r => {
      this.exemplars = r.exemplars;
      this.exemplarCount.set(r.exemplars.length);
      this.series.set(r.series);
      this.loading.set(false);
      this.cdr.markForCheck();
    });
  }

  /**
   * A failed query still answers `empty` — the chart has to draw something — but a 503 also records
   * the server's sentence, so the page says the store cannot answer instead of "No data in this
   * window" (#95). Any other error keeps its old, quiet empty.
   */
  private orEmpty<T>(err: unknown, empty: T) {
    const message = unavailableMessage(err);
    if (message) this.unavailable.set(message);
    return of(empty);
  }

  /** Expression mode: evaluate left op right and graph the single result series. */
  runExpr() {
    this.heatmap.set(null);
    this.exemplars = [];
    this.exemplarCount.set(0);
    if (!this.exprLeft.metric || !this.exprRight.metric) { this.series.set([]); return; }
    this.loading.set(true);
    this.unavailable.set(null);

    const from = this.fromIso(), to = this.toIso(), step = this.stepStr();
    const side = (s: ExprSide): MetricQueryRequest =>
      ({ metric: s.metric, from, to, step, aggregation: s.agg, filters: parseMetricFilters(s.filters) });

    this.api.queryMetricExpr({
      left: side(this.exprLeft), right: side(this.exprRight),
      op: this.exprOp(), scale: this.exprScale(), name: 'expr',
    }).pipe(catchError(err => this.orEmpty(err, null as unknown as MetricSeriesDto))).subscribe(res => {
      this.series.set(res ? [res] : []);
      this.loading.set(false);
      this.cdr.markForCheck();
    });
  }

  // ── Search history ───────────────────────────────────────────────────────
  /**
   * Run button / Enter in the filters field — the only two gestures that count as
   * "the user deliberately committed a query". runQuery() itself is also the 30 s
   * poll, the visibilitychange refresh, and every control mutation — agg, quantile,
   * top-K, group-by, metric pick (metrics.ts:60,133-134,210-246) — so recording
   * inside runQuery() would write a history row every 30 s forever.
   */
  runAndRecord(): void {
    this.recordHistory();
    this.runQuery();
  }

  /**
   * A rule from the builder's query (design canvas, «Алерты», entry points): the metric, its
   * aggregation and quantile, the label filter as written and the group-by go over as they are, in
   * the names this page's own address uses. The expression mode has none to give: it sums each
   * side to one series, so it cannot split by group.
   */
  createAlert(): void {
    const m = this.selected();
    if (this.mode() !== 'query' || !m) return;
    void this.router.navigate(['/signals/rules/new'], { queryParams: {
      from:    'metrics',
      metric:  m.name,
      agg:     this.aggregation(),
      q:       this.aggregation() === 'quantile' ? String(this.quantile()) : null,
      by:      this.groupBy().length ? this.groupBy() : null,
      filters: this.filtersRaw().trim() || null,
    } });
  }

  private recordHistory(): void {
    if (this.mode() !== 'query') return; // expr mode has no canonical form — see serialiseQuery
    const m = this.selected();
    if (!m) return;
    this.history.record(serialiseQuery(m.name, this.aggregation(), this.quantile(), this.groupBy(), this.filtersRaw()));
  }

  /** Compact one-line rendering of a saved query for the history panel, e.g.
   *  "http.server.request.duration · p95 by service.name · env=prod". Falls back to
   *  the raw string on anything that doesn't parse (defensive only — every row here
   *  was written by serialiseQuery below). */
  historyDisplay = (raw: string): string => {
    const p = parseQuery(raw);
    if (!p) return raw;
    const agg = p.agg === 'quantile' ? `p${Math.round(p.quantile * 100)}` : p.agg;
    let s = `${p.metric} · ${agg}`;
    if (p.groupBy.length) s += ` by ${p.groupBy.join(', ')}`;
    if (p.filters)        s += ` · ${p.filters}`;
    return s;
  };

  /**
   * Apply a saved search from the history panel. Replicates loadCatalog()'s
   * pending-application order directly onto the signals — mode → selected →
   * aggregation → quantile → groupBy → filtersRaw (metrics.ts:193-204) — rather
   * than routing through selectMetric(), which unconditionally wipes
   * filters/groupBy (metrics.ts:213-216) and would discard the very fields this
   * is restoring.
   *
   * A metric that has aged out of the catalog since it was recorded is reported
   * through historyMetricMissing / the page's "no metric" empty state, instead of
   * silently running whatever loadCatalog()'s own fallback would have picked — a
   * different metric running under a history entry the user didn't choose would
   * be worse than nothing.
   */
  applyHistoryQuery(raw: string): void {
    const parsed = parseQuery(raw);
    if (!parsed) return; // malformed row — every row this page wrote parses

    if (!this.catalogLoaded) { this.pendingHistory = raw; return; }

    const m = this.catalog().find(c => c.name === parsed.metric);
    if (!m) {
      this.selected.set(null);
      this.historyMetricMissing.set(parsed.metric);
      return;
    }

    this.historyMetricMissing.set(null);
    // Re-record, as Events and Traces both do on a history click: the server prunes
    // unpinned rows past the 10 most recent on every record, so an entry reused only
    // by clicking would otherwise never refresh its recency and be evicted while in
    // active use.
    this.history.record(raw);
    this.mode.set('query');
    this.selected.set(m);
    this.aggregation.set(parsed.agg);
    this.quantile.set(parsed.quantile);
    this.groupBy.set(parsed.groupBy);
    this.filtersRaw.set(parsed.filters);
    // A heatmap cannot represent grouped series: runQuery's heatmap branch requires an
    // empty group-by, so restoring a grouped entry while the view is in heatmap mode
    // rendered a permanently null heatmap over data that was arriving fine.
    if (m.type !== 'Histogram' || parsed.groupBy.length) this.viewMode.set('lines');
    this.runQuery();
  }

  // ── Correlation: heatmap cell → traces in that bucket ──────────────────────
  onHeatmapCell(e: { tsMs: number; loMs: number; hiMs: number; count: number }) {
    const half = this.step() * 1000; // ± one step, in ms
    const hiLabel = isFinite(e.hiMs) ? fmtMs(e.hiMs) : '∞';
    this.corrTitle.set(`Traces · ${fmtMs(e.loMs)}–${hiLabel}`);
    this.corrSub.set(`around ${format(new Date(e.tsMs), 'HH:mm:ss')} · ${e.count} samples`);
    this.corrOpen.set(true);
    this.corrLoading.set(true);
    this.corrTraces.set([]);
    this.api.searchTraces({
      from: new Date(e.tsMs - half).toISOString(),
      to:   new Date(e.tsMs + half).toISOString(),
      // Whole milliseconds around the cell, never below 0: the list applies 0 (D7), and refuses a
      // minimum above the maximum — which a floor of 1 made of the first cell of OTel's default
      // bounds, (−∞, 0], and the refusal would have reached this panel as no traces at all.
      minDurationMs: Math.max(0, Math.floor(e.loMs)),
      maxDurationMs: isFinite(e.hiMs) ? Math.max(0, Math.ceil(e.hiMs)) : undefined,
      limit: 50,
    }).pipe(catchError(() => of([] as TraceRowDto[]))).subscribe(rows => {
      this.corrTraces.set([...rows].sort((a, b) => b.durationNanos - a.durationNanos));
      this.corrLoading.set(false);
      this.cdr.markForCheck();
    });
  }
  closeCorr() { this.corrOpen.set(false); }
  openTrace(traceId: string) { this.router.navigate(['/traces'], { queryParams: { trace: traceId } }); }

  // ── Time helpers ──────────────────────────────────────────────────────────
  private hoursOf(p: string): number { return PRESETS.find(x => x[0] === p)?.[1] ?? 1; }
  private fromIso(): string {
    if (this.preset() === 'custom') return localToIso(this.customFrom) || formatISO(subHours(new Date(), 1));
    return formatISO(subHours(new Date(), this.hoursOf(this.preset())));
  }
  private toIso(): string | undefined {
    return this.preset() === 'custom' ? (localToIso(this.customTo) || undefined) : undefined;
  }

  // ── Chart ─────────────────────────────────────────────────────────────────
  private async draw(canvas: HTMLCanvasElement, series: MetricSeriesDto[]) {
    const seq = ++this.drawSeq;
    this.chart?.destroy();
    this.chart = null;

    const showEx = this.isHistogram() && this.showExemplars()
                   && this.viewMode() === 'lines' && this.mode() === 'query'
                   && this.exemplars.length > 0;
    if (!series.length && !showEx) return;

    const scale  = this.scale();
    const single = series.length === 1;

    const datasets: any[] = series.slice(0, 16).map((s, i) => {
      const color = this.seriesColor(s, i);
      return {
        label: this.seriesLabel(s),
        data: s.points.map(p => ({ x: Math.round(p.ts / 1e6), y: scaledValue(p.value, scale) })),
        borderColor: color, backgroundColor: color + '22',
        fill: single && !showEx, tension: 0.25, pointRadius: 0, borderWidth: 1.5,
      };
    });

    const exIdx = datasets.length;
    if (showEx) {
      datasets.push({
        type: 'scatter', label: 'exemplars',
        data: this.exemplars.map(e => ({ x: Math.round(e.ts / 1e6), y: scaledValue(e.value, scale) })),
        // Neutral: an exemplar is an ordinary trace, and a red dot would read as a failed one.
        backgroundColor: cssVar('--text-primary', '#F1F4F5'), borderColor: cssVar('--bg-card', '#323839'), borderWidth: 1,
        radius: 3.5, hoverRadius: 6, order: -1,
      });
    }

    const opts = lineOpts(!single || showEx);
    if (showEx && this.canReadTraces()) {
      opts.onClick = (_e: any, els: any[]) => {
        for (const el of els) if (el.datasetIndex === exIdx) {
          const t = this.exemplars[el.index]?.traceId; if (t) this.openTrace(t); return;
        }
      };
      opts.onHover = (e: any, els: any[]) => {
        const hit = els.some(el => el.datasetIndex === exIdx);
        const t = e?.native?.target; if (t) t.style.cursor = hit ? 'pointer' : 'default';
      };
    }

    const ChartCtor = await loadChart();
    if (seq !== this.drawSeq) return; // superseded by a newer draw while loading
    this.chart = new ChartCtor(canvas, { type: 'line', data: { datasets }, options: opts });
  }

  private seriesColor(s: MetricSeriesDto, i: number): string {
    const svc = s.labels['service.name'];
    return svc ? serviceColor(svc) : seriesColor(i);
  }

  seriesLabel(s: MetricSeriesDto): string {
    const entries = Object.entries(s.labels);
    if (!entries.length) return s.name;
    return entries.map(([k, v]) => `${k}=${v}`).join(', ').slice(0, 60);
  }

  // ── View helpers ──────────────────────────────────────────────────────────
  typeShort(t: string): string { return t === 'Histogram' ? 'H' : t === 'Counter' ? 'C' : 'G'; }
  typeColor(t: string): string { return t === 'Histogram' ? 'var(--syn-function)' : t === 'Counter' ? 'var(--info)' : 'var(--success)'; }
  fmtNum(n: number): string {
    if (!isFinite(n)) return '—';
    if (n >= 1_000_000) return (n / 1_000_000).toFixed(1) + 'M';
    if (n >= 1_000)     return (n / 1_000).toFixed(1) + 'k';
    return String(n);
  }
  corrDur(nanos: number): string { return fmtMs(nanos / 1e6); }
  corrTime(nanos: number): string { return format(new Date(Math.round(nanos / 1e6)), 'HH:mm:ss.SSS'); }
}

// ── Module helpers ────────────────────────────────────────────────────────────

/**
 * A point's plotted y. The server answers a NaN or ±Infinity value as `null` (#92), and Chart.js
 * draws a `null` y as a gap — but `null * scale` is 0, which drew every such point as a drop to zero.
 */
export function scaledValue(value: number | null, scale: number): number | null {
  return value == null ? null : value * scale;
}

function defaultAgg(m: MetricCatalogDto): MetricAggregation {
  return m.type === 'Histogram' ? 'quantile' : m.type === 'Counter' ? 'rate' : 'avg';
}

/**
 * The committed builder tuple, serialised as a canonical query string in a fixed key
 * order — the same param names and omission rules syncUrl already uses for the URL
 * (metric/agg/q/gb/filters, metrics.ts:162-178), minus the time range: a saved search
 * is a saved *query*, not a saved *window*, exactly like the page's own URL contract
 * keeps them separate. URLSearchParams gives matching, symmetric percent-encoding in
 * both directions instead of a hand-rolled join/split that would break on a filter
 * value containing '&' or '='.
 *
 * Expr A∘B mode has no canonical form here — syncUrl itself nulls every builder param
 * while in expr mode (nothing to serialise), so expr runs are deliberately never
 * recorded; see the mode guard in MetricsComponent.recordHistory.
 *
 * The keys to group by keep the spelling the rows saved before were written in — one gb,
 * joined with commas — while no key has a comma: a saved row is matched by its text, so a
 * pinned query run again stays one row. A key with a comma, which that spelling splits in
 * two, puts each key in a by of its own (groupByParam reads both).
 */
function serialiseQuery(metric: string, agg: MetricAggregation, quantile: number, groupBy: string[], filters: string): string {
  const p = new URLSearchParams();
  p.set('metric', metric);
  p.set('agg', agg);
  if (agg === 'quantile') p.set('q', String(quantile));
  if (groupBy.some(k => k.includes(','))) for (const key of groupBy) p.append('by', key);
  else if (groupBy.length)                  p.set('gb', groupBy.join(','));
  const f = filters.trim();
  if (f) p.set('filters', f);
  return p.toString();
}

interface ParsedQuery { metric: string; agg: MetricAggregation; quantile: number; groupBy: string[]; filters: string; }

/** Inverse of {@link serialiseQuery}. Tolerant of unknown keys — a param added to the
 *  grammar later shouldn't break rows an older version of this page already wrote —
 *  and returns null only when the one required field, metric, is missing. */
function parseQuery(s: string): ParsedQuery | null {
  const p = new URLSearchParams(s);
  const metric = p.get('metric');
  if (!metric) return null;
  return {
    metric,
    agg:      (p.get('agg') as MetricAggregation) || 'rate',
    quantile: p.get('q') ? +p.get('q')! : 0.95,
    groupBy:  groupByParam(p),
    filters:  p.get('filters') ?? '',
  };
}

function niceStepSec(rangeSec: number, target = 200): number {
  const ideal = rangeSec / target;
  for (const s of NICE_STEPS_SEC) if (s >= ideal) return s;
  return NICE_STEPS_SEC[NICE_STEPS_SEC.length - 1];
}
function fmtStep(sec: number): string {
  if (sec < 60) return sec + 's';
  if (sec < 3600) return (sec / 60) + 'm';
  return (sec / 3600) + 'h';
}
function fmtMs(ms: number): string {
  if (!isFinite(ms)) return '∞';
  return ms >= 1000 ? (ms / 1000).toFixed(2) + 's' : ms.toFixed(1) + 'ms';
}

/** datetime-local ("yyyy-MM-ddTHH:mm") → ISO-8601, or '' when empty/invalid. */
function localToIso(local: string): string {
  if (!local) return '';
  const d = new Date(local);
  return isNaN(d.getTime()) ? '' : d.toISOString();
}

function cssVar(name: string, fallback: string): string {
  const v = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
  return v || fallback;
}

function lineOpts(showLegend: boolean): any {
  const grid    = cssVar('--border', '#454C4D');
  const tick    = cssVar('--text-muted', '#AFB6B8');
  const legendC = cssVar('--text-secondary', '#D0D5D7');
  const tipBg   = cssVar('--bg-elevated', '#41484A');
  const tipText = cssVar('--text-primary', '#F1F4F5');
  const accent  = cssVar('--accent', '#70E1D5');
  const tickPx  = rootPx('--fs-2xs', 10);
  return {
    responsive: true, maintainAspectRatio: false, animation: false,
    interaction: { mode: 'index', intersect: false },
    scales: {
      x: {
        type: 'linear',
        ticks: { color: tick, maxTicksLimit: 7, font: { size: tickPx },
                 callback: (v: any) => format(new Date(Number(v)), 'HH:mm') },
        grid: { color: grid }, border: { display: false },
      },
      y: { ticks: { color: tick, font: { size: tickPx } }, grid: { color: grid }, border: { display: false } },
    },
    plugins: {
      legend: { display: showLegend, position: 'bottom',
                labels: { color: legendC, font: { size: tickPx }, boxWidth: 10, boxHeight: 10, usePointStyle: true } },
      tooltip: { backgroundColor: tipBg, borderColor: grid, borderWidth: 1,
                 titleColor: tipText, bodyColor: legendC, padding: 8,
                 callbacks: {
                   // The x scale is linear (ms epoch); without this the tooltip title
                   // would show the raw millisecond number instead of a readable time.
                   title: (items: any[]) => items.length
                     ? format(new Date(Number(items[0].parsed.x)), 'yyyy-MM-dd HH:mm:ss')
                     : '',
                 } },
      zoom: {
        pan:  { enabled: true, mode: 'x', modifierKey: 'shift' },
        zoom: { drag: { enabled: true, backgroundColor: accent + '26', borderColor: accent, borderWidth: 1 },
                wheel: { enabled: true }, mode: 'x' },
      },
    },
  };
}
