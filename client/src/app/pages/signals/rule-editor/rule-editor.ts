import { ExpressionComponent } from '../../../shared/components/expression';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, signal, viewChild, viewChildren,
} from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { EMPTY, Subject, catchError, concat, distinctUntilChanged, map, of, switchMap, timer } from 'rxjs';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { ViewPermission } from '../../../core/models/auth.model';
import { MetricCatalogDto } from '../../../core/models/metric.model';
import { MayLeave } from '../../../core/guards/may-leave.guard';
import {
  AlertComparator, AlertDraft, AlertMeasureKind, AlertPreviewHistory, AlertPreviewResult, AlertReadRoad, AlertRuleError,
  AlertRuleUpsertRequest, AlertSeverity, AlertSource, PreviewRange, TraceMetricKind,
} from '../../../core/models/alert.model';
import { FilterFieldComponent } from '../../../shared/components/filter-field/filter-field';
import { SuggestInputDirective } from '../../../shared/suggest/suggest-input.directive';
import { serverSentence, unavailableMessage } from '../../../shared/utils/unavailable';
import {
  ROOT_CONDITION, TRACEQL_KEYS, TRACEQL_TOKENS, asTheListReads, durationCondition, tqlString, windowForMinimum,
} from '../../../shared/utils/traceql';
import { groupByParam, metricFiltersText, parseMetricFilters, unparsedMetricFilters } from '../../../shared/utils/metric-filters';
import { BUILTIN_SUGGESTIONS } from '../../events/store/events-filter.util';
import { RuleChannelsComponent } from '../rule-channels/rule-channels';
import {
  MAX_GROUPS_LIMIT, QUANTILES, RuleDraft, TRACE_MEASURES, blankDraft, clampGroups, definitionOnly, draftToRequest,
  fmtCover as coverText, fmtThreshold as thresholdText, fmtValue, isTraceQuery, measureText, metricQueryText, previewVerdict,
  quantileLabel as quantileText, ruleToDraft, traceMeasureText, traceMeasureUnit,
} from '../rule-draft';
import { RuleChart, ruleChart, suggestThreshold } from './rule-chart';

/** The validate call's verdict on the rule's definition, shown under the field it is about. */
type CheckState =
  | { state: 'idle' }
  | { state: 'checking' }
  | { state: 'ok'; query: string | null; road: AlertReadRoad | null }
  | { state: 'error'; error: string; field: string | null };

/** One read of the preview: what was asked, and with which condition — the verdict it comes back with is that condition's. */
interface PreviewRun {
  req: AlertRuleUpsertRequest;
  key: string;
  range: PreviewRange;
  comparator: AlertComparator;
}

/** The page a rule was started from: its Alert button hands over what the page showed. */
type FromPage = 'Logs' | 'Traces' | 'Metrics';

/** What one source watches — a log filter is not TraceQL, a property is not a span attribute or a label. */
type SourceFields = Pick<RuleDraft, 'filter' | 'measureKind' | 'measureProperty' | 'groupBy' | 'perGroup' | 'noData'>;

/**
 * Group-by keys a notification may carry without a second thought: each source's built-in fields,
 * not a property's, an attribute's or a label's values — a log property called <code>name</code>
 * is not the span's name.
 */
const BUILTIN_KEYS: Record<AlertSource, ReadonlySet<string>> = {
  Log:    new Set(['@service', 'ServiceName', 'service.name', '@l', 'Level']),
  Trace:  new Set(['service', 'name', 'span.name', 'kind', 'span.kind', 'status']),
  Metric: new Set(['service.name']),
};

/** Each comparison's opposite: what holds of a value the rule's condition does not hold of. */
const OPPOSITE: Record<AlertComparator, AlertComparator> = {
  GreaterThan: 'LessOrEqual', GreaterOrEqual: 'LessThan', LessThan: 'GreaterOrEqual', LessOrEqual: 'GreaterThan',
};

/** A trace rule saved before TraceQL rules, its statistic as the measure that reads the same figure. */
const LEGACY_MEASURE: Record<TraceMetricKind, AlertMeasureKind> = {
  ErrorRatePct: 'ErrorRate', P50Ms: 'P50', P95Ms: 'P95', P99Ms: 'P99', AvgDurationMs: 'Avg', SpanCount: 'Count',
};

/**
 * When the per-service statistics cannot vouch for a window, so that a trace rule they can answer
 * reads its spans. One wording, wherever the editor says it.
 */
const STATS_UNSURE = 'spans counted that may have started outside the window (a segment whose statistics an older release '
  + 'wrote, or more edge blocks than one read cuts), or part of the window they could not read';

/**
 * When such a rule keeps the statistics after all: its spans could not all be read either. One
 * wording, wherever the editor says it.
 */
const SPANS_CANNOT = "more than 10 000 spans in the window, data the store cannot read, or a span read that ran out of the rule's 10 s";

/** A history range, in seconds. */
const RANGE_SECONDS: Record<PreviewRange, number> = { '1h': 3600, '6h': 21600, '24h': 86400, '7d': 604800 };

/** The durations the condition offers, in seconds. */
const DURATIONS = [0, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 21600, 43200, 86400];

/**
 * A rule on a page of its own (design canvas, «Алерты»): what to watch in the language of its
 * source's page — the Logs page's filter field for a log rule, the Traces page's TraceQL for a trace
 * rule, the Metrics page's metric and label filter for a metric rule — what to compute, how to
 * split it, the condition and the channels; beside it, the preview — the rule's value now and
 * replayed over a range, read by the server exactly as a check reads it.
 *
 * <p>Reached from the rule list (<code>/signals/rules/:id</code>, <code>/signals/rules/new</code>)
 * and from the Alert button of the Logs, Traces and Metrics pages, which pass what the page shows.
 * Nothing here reads a filter by rules of its own: the server takes a Logs search or a
 * <code>select</code> apart, parses TraceQL and checks a metric rule — the same calls a save makes.</p>
 */
@Component({
  selector: 'app-rule-editor',
  imports: [ExpressionComponent, FormsModule, LucideAngularModule, RouterLink, FilterFieldComponent, SuggestInputDirective, RuleChannelsComponent],
  templateUrl: './rule-editor.html',
  styleUrl: './rule-editor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(window:beforeunload)': 'onBeforeUnload($event)' },
})
export class RuleEditorComponent implements MayLeave {
  private readonly api    = inject(ApiService);
  private readonly auth   = inject(AuthService);
  private readonly route  = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly injector = inject(Injector);
  /**
   * Rules are an admin's to write, and so are the calls that read for one — validate, draft,
   * preview (the server keeps all of them to admins). Anyone else sees the rule as it is stored.
   */
  readonly canSave = this.auth.isAdmin;

  readonly sources: AlertSource[]     = ['Log', 'Metric', 'Trace'];
  readonly severities: AlertSeverity[] = ['Info', 'Warning', 'Critical'];
  readonly comparators: { v: AlertComparator; label: string }[] = [
    { v: 'GreaterThan', label: '>' }, { v: 'GreaterOrEqual', label: '≥' },
    { v: 'LessThan', label: '<' }, { v: 'LessOrEqual', label: '≤' },
  ];
  readonly measures: { kind: AlertMeasureKind; label: string }[] = [
    { kind: 'Count', label: 'count of events' }, { kind: 'CountOf', label: 'count with a property' },
    { kind: 'Sum', label: 'sum of' }, { kind: 'Avg', label: 'average of' },
    { kind: 'Min', label: 'minimum of' }, { kind: 'Max', label: 'maximum of' },
  ];
  readonly traceMeasures = TRACE_MEASURES;
  readonly aggregations = ['last', 'avg', 'min', 'max', 'sum', 'rate', 'increase', 'quantile'];
  readonly quantiles = QUANTILES;
  readonly traceMetrics: { v: TraceMetricKind; label: string }[] = [
    { v: 'ErrorRatePct', label: 'error rate, %' }, { v: 'P50Ms', label: 'p50 duration' }, { v: 'P95Ms', label: 'p95 duration' },
    { v: 'P99Ms', label: 'p99 duration' }, { v: 'AvgDurationMs', label: 'average duration' }, { v: 'SpanCount', label: 'span count' },
  ];
  /** The Traces page's examples, as its search bar offers them. */
  readonly traceExamples = ['{ status = error }', '{ duration > 500ms }', '{ .http.status_code >= 500 }'];
  /** What the TraceQL field suggests: the Traces page's own vocabulary. */
  readonly traceqlTokens = TRACEQL_TOKENS as string[];
  readonly ranges: PreviewRange[] = ['1h', '6h', '24h', '7d'];
  readonly maxGroupsLimit = MAX_GROUPS_LIMIT;
  // Documented literally (interpolation emits the {{…}} as text) — not evaluated as template expressions.
  readonly templateHint = 'Placeholders: {{name}} {{value}} {{threshold}} {{severity}} {{state}} {{source}}, '
    + 'and for a rule split by groups {{groups}} {{group}} {{count}}. Empty: the default message.';

  readonly draft      = signal<RuleDraft>(blankDraft());
  readonly loading    = signal(true);
  readonly loadError  = signal<string | null>(null);
  /** The Logs page's query could not be taken apart for a reason other than its own — said, and the rule starts empty. */
  readonly draftError = signal<string | null>(null);
  readonly isNew      = signal(true);
  readonly fromPage   = signal<FromPage | null>(null);
  /**
   * From the Traces page's Filter mode: what a rule on its search counts — the traces the list shows,
   * by their root span, or spans — and the service and the status the search named, for the words
   * under the filter (filterModeNote). Null from anywhere else.
   */
  readonly tracesSearch = signal<{ counts: 'traces' | 'spans'; service: string; status: string } | null>(null);
  /**
   * The Filter mode's minimum duration, in milliseconds as the page sent it, when it is past half of
   * the window a new rule watches, and the window it set for it — twice the minimum, up to a whole
   * minute (windowForMinimum) — for the line under the window (windowNote).
   */
  readonly traceMinimum = signal<{ ms: number; windowSeconds: number } | null>(null);
  /** A Logs table with several value columns: the ones the rule could watch. */
  readonly columns    = signal<AlertDraft['measures']>([]);
  readonly propNames  = signal<string[]>([]);
  /** The metrics the store has seen — names, kinds and label keys — for someone who may view metrics. */
  readonly catalog    = signal<MetricCatalogDto[] | null>(null);
  readonly newKey     = signal('');
  /** A metric rule's label filter as it is typed; the rule holds what it parses to. */
  readonly labelsInput = signal('');
  /** The label filter in the field was typed — here, or on the Metrics page — not written back from a saved rule. */
  private readonly labelsTyped = signal(false);

  readonly check        = signal<CheckState>({ state: 'idle' });
  readonly range        = signal<PreviewRange>('24h');
  readonly preview      = signal<AlertPreviewResult | null>(null);
  readonly previewError = signal<string | null>(null);
  readonly previewing   = signal(false);
  /** The read the preview on screen came from — it goes stale when the rule changes. */
  private readonly previewed = signal<PreviewRun | null>(null);
  /** The read on its way; a new one replaces it, and the one before is cancelled. */
  private inFlight: PreviewRun | null = null;
  /** Each read asked for — or null, which cancels the one on its way and asks for none. */
  private readonly previewRuns = new Subject<PreviewRun | null>();
  /** What each source watched before the source was changed — given back on return. */
  private readonly stash = new Map<AlertSource, SourceFields>();
  readonly saving     = signal(false);
  readonly saveError  = signal<AlertRuleError | null>(null);
  readonly testStatus = signal('');

  /** The TraceQL field, which takes the focus from the button that writes an old rule as TraceQL. */
  private readonly tqlInput = viewChild<ElementRef<HTMLInputElement>>('tqlInput');
  /** The field a split key is typed in, and the keys' remove buttons — where its focus goes when the fourth takes it away. */
  private readonly keyInput = viewChild<ElementRef<HTMLInputElement>>('keyInput');
  private readonly keyRemovers = viewChildren<ElementRef<HTMLButtonElement>>('keyRemove');

  /** What the filter field suggests: the language's words, then the properties the store has seen. */
  readonly suggestions = computed(() => [...BUILTIN_SUGGESTIONS, ...this.propNames()]);
  /** Property names alone — for the measure's property and the group-by keys. */
  readonly keySuggestions = computed(() => ['@service', '@l', ...this.propNames()]);

  readonly isLog         = computed(() => this.draft().source === 'Log');
  readonly isMetric      = computed(() => this.draft().source === 'Metric');
  readonly isTrace       = computed(() => this.draft().source === 'Trace');
  /** A trace rule set by TraceQL and a measure; a trace rule saved before them is not one. */
  readonly isTraceQL     = computed(() => isTraceQuery(this.draft()));
  readonly isSplit       = computed(() => (this.isLog() || this.isTraceQL() || this.isMetric()) && this.draft().groupBy.length > 0);
  readonly needsProperty = computed(() => this.isLog() && this.draft().measureKind !== 'Count');
  /** The value is a count of what the window holds: a group with none of it is at 0. */
  readonly countsEvents  = computed(() => (this.isLog() || this.isTraceQL()) && this.draft().measureKind === 'Count');
  readonly effectiveComparator = computed<AlertComparator>(() => this.isLog() && this.draft().noData ? 'LessThan' : this.draft().comparator);
  readonly effectiveThreshold  = computed(() => this.isLog() && this.draft().noData ? 1 : +this.draft().threshold);
  readonly firesAbove    = computed(() => this.effectiveComparator() === 'GreaterThan' || this.effectiveComparator() === 'GreaterOrEqual');
  readonly title         = computed(() => this.draft().name.trim() || (this.isNew() ? 'New rule' : 'Rule'));
  readonly kindLabel     = computed(() =>
    `${this.draft().source}${this.isSplit() ? (this.draft().perGroup ? ' · per group' : ' · worst group') : ''}`);
  readonly measureLabel  = computed(() => this.isTraceQL()
    ? traceMeasureText(this.draft().measureKind)
    : measureText(this.draft().measureKind, this.draft().measureProperty || '…'));
  /** The unit of the value: a trace rule's ms or %, none for the rest. */
  readonly unit = computed(() => {
    const d = this.draft();
    if (this.isTraceQL()) return traceMeasureUnit(d.measureKind);
    if (this.isTrace()) return d.traceMetric === 'ErrorRatePct' ? '%' : d.traceMetric === 'SpanCount' ? '' : 'ms';
    return '';
  });
  /** Р4: a key's values go into the notifications; a key other than a built-in field of the rule's source is worth a word. */
  readonly keysCarryData = computed(() => {
    const builtIn = BUILTIN_KEYS[this.draft().source];
    return this.draft().groupBy.some(k => !builtIn.has(k));
  });
  /** The keys the split field suggests: the Logs store's properties, TraceQL's fields, or this metric's labels. */
  readonly splitSuggestions = computed(() =>
    this.isLog() ? this.keySuggestions() : this.isTrace() ? TRACEQL_KEYS as string[] : this.labelKeys());
  /** The groups past the threshold in the window read now — all of them, as the server counted, not only the ones it listed. */
  readonly pastNow       = computed(() => {
    const p = this.preview();
    return p?.groupsPast ?? p?.groups?.filter(g => g.wouldFire).length ?? 0;
  });
  /** The comparison the preview on screen was read with — not the draft's, which may have changed since. */
  readonly previewComparator = computed(() => this.previewed()?.comparator ?? this.effectiveComparator());
  /** The preview on screen was read with a condition that fires above the threshold. */
  readonly previewFiresAbove = computed(() => this.previewComparator() === 'GreaterThan' || this.previewComparator() === 'GreaterOrEqual');
  /**
   * What a rule made from the Traces page's Filter mode counts, against what the page listed — the
   * words of the design canvas («Алерты», Alerts-from-traces), as one sentence or two. A search of the
   * root's fields: the rule counts traces, by their root — and a status, which it reads off the root
   * alone, is the one place where its count and the list differ. A service: the spans of that
   * service. Only a status, or nothing: spans. A note on the root holds while the filter still has
   * the root condition, and one on the service while it still has that service: a filter edited
   * away from them counts spans, and says so in the last words. Null from anywhere else.
   */
  readonly filterModeNote = computed(() => {
    const search = this.tracesSearch();
    if (!search) return null;
    const filter = this.draft().filter;
    if (search.counts === 'traces' && filter.includes(ROOT_CONDITION)) {
      const status = search.status.toLowerCase();
      if (status === 'error') return `${COUNTS_TRACES} ${ERROR_BESIDE}`;
      if (status === 'ok' || status === 'unset') return `${COUNTS_TRACES} ${okBeside(status === 'ok' ? 'OK' : 'Unset')}`;
      return COUNTS_TRACES;
    }
    if (search.service && filter.includes(`service = ${tqlString(search.service)}`)) return countsServiceSpans(search.service);
    return COUNTS_SPANS;
  });

  /**
   * The line under the window for a long minimum duration of the Traces page's Filter mode: the window
   * it set, and why — while the window and the bound are the ones the search set. Null otherwise.
   */
  readonly windowNote = computed(() => {
    const min = this.traceMinimum();
    const d = this.draft();
    if (!min || d.windowSeconds !== min.windowSeconds || !d.filter.includes(durationCondition('>=', min.ms))) return null;
    const shown = min.ms % 1000 === 0 ? this.fmtSpan(min.ms / 1000) : `${String(min.ms)} ms`;
    return `Twice the Traces filter's minimum duration, ${shown}: a span counts only once it has ended, and one longer than the window never does.`;
  });

  /**
   * The metric named, as the store has seen it: its kind, series and label keys. Null for one it has
   * not. Found in any case, as the engine finds a metric by its name: the catalog's entry spelled as
   * the rule spells it, when it holds one, else the first it holds in another case.
   */
  readonly metricInfo = computed(() => {
    const name = this.draft().metric.trim();
    const catalog = this.catalog();
    if (!name || !catalog) return null;
    const upper = name.toUpperCase();
    return catalog.find(m => m.name === name) ?? catalog.find(m => m.name.toUpperCase() === upper) ?? null;
  });
  readonly metricNames = computed(() => (this.catalog() ?? []).map(m => m.name));
  /** This metric's label keys: the filter's suggestions and the split's choices. */
  readonly labelKeys = computed(() => this.metricInfo()?.labelKeys ?? []);
  /** The keys a metric rule may split by: its labels, then any key it has that the store has not seen. */
  readonly splitChoices = computed(() => {
    const keys = this.labelKeys();
    return [...keys, ...this.draft().groupBy.filter(k => !keys.includes(k))];
  });
  /**
   * The label filter's pairs that are not key=value: left out of it, as the Metrics page leaves them
   * out — of a filter typed, here or on the Metrics page. A saved rule's filter, written back into
   * the field, holds no pair left out: what it holds is the next note's.
   */
  readonly labelsLeftOut = computed(() => this.labelsTyped() ? unparsedMetricFilters(this.labelsInput()) : []);
  /**
   * A saved rule's label filter pairs the field cannot write back as they are — a value with a comma
   * in it, an empty value: the rule reads them as saved until the field is edited, which rewrites them.
   */
  readonly labelsUnwritable = computed(() => {
    if (this.labelsTyped() || !this.isMetric()) return [];
    const saved = this.draft().labels ?? {};
    const back = parseMetricFilters(metricFiltersText(saved)) ?? {};
    return Object.entries(saved).filter(([k, v]) => back[k] !== v).map(([k, v]) => `${k}=${v}`);
  });

  readonly fieldError = (field: string) => computed(() => {
    const c = this.check();
    return c.state === 'error' && (c.field ?? 'filter') === field ? c.error : null;
  });
  readonly filterError      = this.fieldError('filter');
  readonly measureError     = this.fieldError('measure');
  readonly groupByError     = this.fieldError('groupBy');
  readonly aggregationError = this.fieldError('aggregation');
  readonly quantileError    = this.fieldError('quantile');
  readonly labelsError      = this.fieldError('labels');

  /** What the validate call and the preview depend on; the preview goes stale when it changes. */
  private readonly definitionKey = computed(() => {
    const d = this.draft();
    return JSON.stringify([
      d.source, d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData, d.perGroup, d.maxGroups,
      d.metric, d.aggregation, d.quantile, d.labels, d.legacyTrace, d.service, d.traceMetric, d.windowSeconds, d.forSeconds,
      d.threshold, d.comparator,
    ]);
  });
  readonly previewStale = computed(() => this.preview() !== null && this.previewed()?.key !== this.definitionKey());

  /**
   * The part of a rule the server checks — a log rule's filter, measure and keys; a TraceQL rule's
   * filter, measure and keys; a metric rule's aggregation, label filter and keys; a trace rule saved
   * before TraceQL rules, for its road. Null: nothing to check.
   */
  private readonly validationKey = computed(() => {
    const d = this.draft();
    if (!this.canSave()) return null;
    switch (d.source) {
      case 'Log':    return JSON.stringify([d.source, d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData]);
      // No metric named: nothing to check yet — the server refuses a rule with none, and a save says so.
      case 'Metric': return d.metric.trim()
        ? JSON.stringify([d.source, d.metric.trim(), d.aggregation, d.quantile, d.labels, d.groupBy, d.perGroup])
        : null;
      default:       return d.legacyTrace
        ? JSON.stringify([d.source, 'legacy', d.service, d.traceMetric])
        : JSON.stringify([d.source, d.filter, d.measureKind, d.groupBy, d.perGroup]);
    }
  });

  /** Drawn against the draft's own condition — moving the threshold moves the line and the shading at once. */
  readonly chart = computed<RuleChart | null>(() =>
    ruleChart(this.preview()?.history ?? null, this.effectiveThreshold(), this.effectiveComparator()));
  readonly suggested = computed(() =>
    this.firesAbove() ? suggestThreshold(this.preview()?.history?.p95 ?? null) : null);
  /**
   * The Logs page query the rule reads, as the server builds it — "Open in Logs" opens it there.
   * None while the definition is being checked or does not parse: the query of the text before
   * is not this text's.
   */
  readonly logsQuery = computed(() => {
    const c = this.check();
    if (c.state === 'checking' || c.state === 'error') return null;
    if (c.state === 'ok') return c.query ?? (this.isLog() ? this.draft().filter : null);
    return this.previewStale() ? null : this.preview()?.query ?? null;
  });
  /**
   * A TraceQL rule's search — "Open in Traces" runs it there. As typed: the Traces page's parser
   * reads it, as the rule's does; none while it is being checked or does not parse.
   */
  readonly tracesQuery = computed(() => {
    const c = this.check();
    if (!this.isTraceQL() || c.state === 'checking' || c.state === 'error') return null;
    return this.draft().filter.trim();
  });
  /**
   * A metric rule's query as the Metrics page shows it, and the page's own address for it. The editor
   * links to that address only while the page can hold the rule as the rule reads it (metricsUnlinked):
   * otherwise the link would open another query.
   */
  readonly metricsQuery = computed(() => this.isMetric() && this.draft().metric.trim() ? metricQueryText(this.draft()) : null);
  readonly metricsParams = computed(() => {
    const d = this.draft();
    return {
      metric: d.metric.trim(), agg: d.aggregation,
      q: d.aggregation === 'quantile' ? String(d.quantile) : null,
      by: d.groupBy.length ? [...d.groupBy] : null,
      filters: metricFiltersText(d.labels) || null,
    };
  });
  /**
   * What the Metrics page cannot hold of a metric rule as the rule reads it, said where the link would
   * be; null when it holds all of it: the label filter's pairs the field cannot write (labelsUnwritable).
   * A key to group by goes whole, a comma in it too — each in a 'by' of its own (groupByParam).
   */
  readonly metricsUnlinked = computed(() => {
    if (!this.isMetric()) return null;
    const why: string[] = [];
    const pairs = this.labelsUnwritable();
    if (pairs.length) why.push(`its label filter cannot hold ${pairs.join('; ')}`);
    return why.length ? why.join(', and ') : null;
  });
  /**
   * Where a trace rule's numbers come from, as the server decides it: what the preview's read took —
   * its spans, or the window's per-service statistics — and before one, what the validate call says
   * a read takes: its spans, or for a rule the statistics can answer, them or its spans
   * (`statsOrSpans`). Null for any other rule, or while the rule as typed is being checked or does
   * not parse: the road of the text before is not this text's.
   */
  readonly road = computed<AlertReadRoad | null>(() => {
    if (!this.isTrace()) return null;
    const c = this.check();
    if (c.state === 'checking' || c.state === 'error') return null;
    const read = this.previewStale() ? null : this.preview()?.road ?? null;
    return read ?? (c.state === 'ok' ? c.road : null);
  });
  /** A trace rule the per-service statistics can answer: a read takes them first, and its spans when they cannot vouch for the window. */
  private readonly statsCanAnswer = computed(() => {
    const c = this.check();
    return c.state === 'ok' && c.road === 'statsOrSpans';
  });
  /** When the statistics cannot vouch for a window, as the road above and the line under the roads say it. */
  readonly statsUnsure = STATS_UNSURE;
  /** When a rule they can answer keeps them after all, as the road above and the line under the roads say it. */
  readonly spansCannot = SPANS_CANNOT;
  /** The line under the roads: what this window's read took, or — before one — what a read takes. */
  readonly roadNote = computed(() => {
    const p = this.preview();
    switch (this.road()) {
      case 'spans':        return !this.statsCanAnswer() ? 'This rule is read from its spans.'
        : p?.partial ? 'The per-service statistics could not vouch for this window, so it was read from its spans — all but a part of them that could not be read.'
        : 'The per-service statistics could not vouch for this window, so it was read from its spans: one read took every one of them.';
      case 'stats':        return p?.outsideAtMost || p?.unreadData
        ? `This window was read from the per-service statistics, which could not vouch for all of it: its spans could not all be read either — ${SPANS_CANNOT}.`
        : 'This window was read from the per-service statistics: every span that started in it.';
      case 'statsOrSpans': return `This rule is read from the per-service statistics, or from its spans when the statistics cannot vouch for the window — ${STATS_UNSURE} — and one read takes them all.`;
      default:             return null;
    }
  });

  /** What the draft was when it was loaded — what leaving the page would lose is the difference. */
  private baseline: string | null = null;
  /** Saved: the page is left on purpose. */
  private leaving = false;

  constructor() {
    // The server's checks, a moment after typing stops: the same checks a save makes, with nothing
    // read. The answer for the text before is dropped the moment the text changes — not when typing
    // stops — so "Valid" never stands under a filter it was not given.
    toObservable(this.validationKey).pipe(
      distinctUntilChanged(),
      switchMap(key => key === null
        ? of<CheckState>({ state: 'idle' })
        : concat(
            of<CheckState>({ state: 'checking' }),
            timer(300).pipe(switchMap(() =>
              this.api.validateAlert(definitionOnly(draftToRequest(this.draft()))).pipe(
                map(r => ({ state: 'ok', query: r.query ?? null, road: r.road ?? null }) as CheckState),
                catchError((e: unknown) => of(checkError(e)))))))),
      takeUntilDestroyed(),
    ).subscribe(c => this.check.set(c));

    // One preview in flight. A new read — another range, Enter again, "read it again" — cancels
    // the one before, and so do another source and leaving the page: the request is aborted and
    // the server stops reading, giving back the search slot a history check holds. An answer that
    // arrives is always the answer to the last read asked for.
    this.previewRuns.pipe(
      switchMap(run => run === null ? EMPTY : this.api.previewAlert(run.req).pipe(
        map(p => ({ run, p, error: null as unknown })),
        catchError((e: unknown) => of({ run, p: null as AlertPreviewResult | null, error: e })))),
      takeUntilDestroyed(),
    ).subscribe(({ run, p, error }) => {
      this.inFlight = null;
      this.previewing.set(false);
      if (p) {
        this.preview.set(p);
        this.previewed.set(run);
      } else {
        this.preview.set(null);
        this.previewError.set(unavailableMessage(error) ?? serverSentence(error) ?? 'The preview failed.');
      }
    });

    this.load();
  }

  // ── Loading ─────────────────────────────────────────────────────────────────

  private load(): void {
    // Property names are read from the log store, the catalog from the metric store: each asked
    // only by someone who may view it.
    if (this.auth.can(ViewPermission.Logs))
      this.api.getPropertyNames().subscribe({ next: p => this.propNames.set(p), error: () => {} });
    if (this.auth.can(ViewPermission.Metrics))
      this.api.getMetricCatalog().subscribe({ next: c => this.catalog.set(c), error: () => {} });

    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isNew.set(false);
      this.api.getAlert(id).subscribe({
        next: r => {
          this.draft.set(ruleToDraft(r));
          this.labelsInput.set(metricFiltersText(r.labels));
          this.labelsTyped.set(false);
          this.ready();
        },
        error: (e: unknown) => {
          this.loadError.set(serverSentence(e) ?? 'The rule could not be loaded.');
          this.loading.set(false);
        },
      });
      return;
    }

    // A new rule is an admin's to make; anyone else has nothing to do on an empty editor.
    if (!this.canSave()) {
      this.loadError.set('Rules are created by an admin.');
      this.loading.set(false);
      return;
    }

    const qp = this.route.snapshot.queryParamMap;
    switch (qp.get('from')) {
      case 'traces':  this.fromTraces(qp); return;
      case 'metrics': this.fromMetrics(qp); return;
      case 'logs':    break;
      default:        this.ready(); return;
    }

    this.fromPage.set('Logs');
    const q = (qp.get('q') ?? '').trim();
    if (!q) { this.patch({ name: 'All events' }); this.ready(); return; }
    this.api.draftAlert(q).subscribe({
      next: dr => { this.applyDraft(dr); this.ready(); },
      error: (e: unknown) => {
        // A 400 is the parser's: the query does not parse (a half-typed filter) — it stays in the
        // field, with the parser's word under it. Anything else is no verdict on the query: the
        // rule starts empty, and says why, rather than taking a whole select for its filter.
        if (e instanceof HttpErrorResponse && e.status === 400) this.patch({ filter: q, name: nameFor(q) });
        else this.draftError.set(`The Logs query could not be taken apart (${serverSentence(e) ?? 'the server did not answer'}), so the rule starts empty. The query was: ${q}`);
        this.ready();
      },
    });
  }

  /**
   * The Traces page's search: its TraceQL as typed — the server's parser reads it here as it does
   * there — counted until another measure is chosen. From the Filter mode: what the rule counts, the
   * service and the status, for the words under the filter; the name made of the search's fields;
   * and a long minimum duration, which sets the window to twice it.
   */
  private fromTraces(qp: { get(name: string): string | null }): void {
    this.fromPage.set('Traces');
    const filterMode = qp.get('mode') === 'filter';
    this.tracesSearch.set(filterMode ? {
      counts: qp.get('counts') === 'traces' ? 'traces' : 'spans',
      // The service as the rule's query holds it, spaces around it too: the words name what it counts.
      service: asTheListReads(qp.get('service') ?? ''), status: qp.get('status')?.trim() ?? '',
    } : null);
    const min = filterMode ? Number(qp.get('min') || NaN) : NaN;
    const windowSeconds = Number.isFinite(min) ? windowForMinimum(min) : null;
    this.traceMinimum.set(windowSeconds != null ? { ms: min, windowSeconds } : null);
    const filter = (qp.get('q') ?? '').trim();
    this.patch({
      source: 'Trace', legacyTrace: false, filter, measureKind: 'Count', measureProperty: '', groupBy: [], perGroup: true,
      name: (filterMode && qp.get('name')?.trim()) || nameFor(filter, null, [], 'all spans'),
      ...(windowSeconds != null ? { windowSeconds } : {}),
    });
    this.ready();
  }

  /**
   * The Metrics page's builder: the metric, its aggregation and quantile, the label filter as it
   * was written and the group-by, as they are — one alert per group of the split.
   */
  private fromMetrics(qp: { getAll(name: string): string[]; get(name: string): string | null }): void {
    this.fromPage.set('Metrics');
    const metric = (qp.get('metric') ?? '').trim();
    const aggregation = (qp.get('agg') || 'last').toLowerCase();
    const quantile = Number(qp.get('q'));
    const groupBy = groupByParam(qp);
    const filters = (qp.get('filters') ?? '').trim();
    this.labelsInput.set(filters);
    this.labelsTyped.set(true);
    this.patch({
      source: 'Metric', metric, aggregation, quantile: quantile > 0 && quantile <= 1 ? quantile : 0.95,
      labels: parseMetricFilters(filters) ?? null, groupBy, perGroup: true,
      name: `${aggregation}(${metric || '…'})${filters ? ' · ' + filters : ''}${groupBy.length ? ' by ' + groupBy.join(', ') : ''}`,
    });
    this.ready();
  }

  private applyDraft(dr: AlertDraft): void {
    const first = dr.measures[0];
    this.columns.set(dr.measures.length > 1 ? dr.measures : []);
    this.patch({
      filter: dr.filter ?? '',
      measureKind: first?.kind ?? 'Count',
      measureProperty: first?.property ?? '',
      groupBy: [...dr.groupBy],
      perGroup: true,
      name: nameFor(dr.filter ?? '', first ? measureText(first.kind, first.property) : null, dr.groupBy),
    });
  }

  /** Loaded: the rule's value is read at once — the editor opens on what the rule would see. */
  private ready(): void {
    this.loading.set(false);
    this.baseline = JSON.stringify(draftToRequest(this.draft()));
    if (!this.isMetric() || this.draft().metric.trim()) this.runPreview();
  }

  /** Changes to the rule not saved yet. */
  private dirty(): boolean {
    return !this.leaving && this.baseline !== null && this.canSave()
      && JSON.stringify(draftToRequest(this.draft())) !== this.baseline;
  }

  /** Whether the page may be left now — asked by the route on Cancel, the crumbs, the nav, anything but Save. */
  mayLeave(): boolean {
    return !this.dirty() || window.confirm('Leave without saving? The changes to this rule will be lost.');
  }

  /** A refresh or a closed tab: the browser asks, if there is something to lose. */
  onBeforeUnload(e: BeforeUnloadEvent): void {
    if (this.dirty()) e.preventDefault();
  }

  // ── Editing ─────────────────────────────────────────────────────────────────

  patch(p: Partial<RuleDraft>): void { this.draft.update(d => ({ ...d, ...p })); }

  /**
   * Another source: what the one before watched — its filter, measure and keys — is kept aside and
   * given back on return; the new one starts from what it had, or from nothing. A log filter is not
   * TraceQL, and a property is neither a span attribute nor a label. A preview on its way is
   * cancelled: its answer is the source's before.
   */
  setSource(source: AlertSource): void {
    const d = this.draft();
    if (d.source === source) return;
    this.stash.set(d.source, {
      filter: d.filter, measureKind: d.measureKind, measureProperty: d.measureProperty,
      groupBy: d.groupBy, perGroup: d.perGroup, noData: d.noData,
    });
    this.patch({
      source,
      ...(this.stash.get(source) ?? { filter: '', measureKind: 'Count', measureProperty: '', groupBy: [], perGroup: true, noData: false }),
    });
    this.preview.set(null);
    this.previewError.set(null);
    this.previewed.set(null);
    this.inFlight = null;
    this.previewing.set(false);
    this.previewRuns.next(null);
  }

  /** The dead-man's switch counts: turned on, it takes the measure back to a count, which the server requires. */
  setNoData(on: boolean): void {
    this.patch(on ? { noData: true, measureKind: 'Count', measureProperty: '' } : { noData: false });
  }

  setMeasure(kind: AlertMeasureKind): void {
    this.patch({ measureKind: kind, measureProperty: kind === 'Count' || !this.isLog() ? '' : this.draft().measureProperty });
  }

  pickColumn(i: number): void {
    const c = this.columns()[i];
    if (c) this.patch({ measureKind: c.kind, measureProperty: c.property ?? '' });
  }

  /** A metric rule's label filter as typed; the rule holds what it parses to — the Metrics page's own reading. */
  setLabels(text: string): void {
    this.labelsInput.set(text);
    this.labelsTyped.set(true);
    this.patch({ labels: parseMetricFilters(text) ?? null });
  }

  /** One of the Traces page's examples, into the filter. */
  useExample(q: string): void { this.patch({ filter: q }); }

  /**
   * A trace rule saved before TraceQL rules, written as one: its service as the filter, its
   * statistic as the measure that reads the same figure. Saved, it is read as every TraceQL rule is
   * — a window with no span has no duration or error rate then, where the old rule read 0; a count
   * is 0 either way. The button goes with the old form, and the focus to the filter that replaces it.
   *
   * <p>The service as the rule holds it and the server reads it: every service only when there is
   * none, and the one named — spaces and all — otherwise. Trimmed, a service of spaces became every
   * service.</p>
   */
  rewriteAsTraceQL(): void {
    const d = this.draft();
    this.patch({
      legacyTrace: false, filter: d.service ? `{ service = ${tqlString(d.service)} }` : '',
      measureKind: LEGACY_MEASURE[d.traceMetric] ?? 'Count', measureProperty: '', groupBy: [], perGroup: true,
    });
    afterNextRender(() => this.tqlInput()?.nativeElement.focus(), { injector: this.injector });
  }

  /**
   * The key typed, added. The fourth takes the field away: when the field had the focus, it goes to
   * the last key's remove button, not to nowhere.
   */
  addKey(): void {
    const k = this.newKey().trim();
    const keys = this.draft().groupBy;
    if (!k || keys.includes(k) || keys.length >= 4) return;
    const focused = this.keyInput()?.nativeElement === document.activeElement;
    this.patch({ groupBy: [...keys, k] });
    this.newKey.set('');
    if (focused && keys.length === 3)
      afterNextRender(() => this.keyRemovers().at(-1)?.nativeElement.focus(), { injector: this.injector });
  }

  removeKey(k: string): void { this.patch({ groupBy: this.draft().groupBy.filter(x => x !== k) }); }

  /** A metric rule's label key, on or off — as the group-by chips of the Metrics page. */
  toggleKey(k: string): void {
    const keys = this.draft().groupBy;
    this.patch({ groupBy: keys.includes(k) ? keys.filter(x => x !== k) : [...keys, k] });
  }

  setMaxGroups(n: number): void { this.patch({ maxGroups: clampGroups(n) }); }

  useSuggested(): void {
    const v = this.suggested();
    if (v !== null) this.patch({ threshold: v });
  }

  // ── Preview ─────────────────────────────────────────────────────────────────

  runPreview(range: PreviewRange = this.range()): void {
    if (!this.canSave()) return;   // the server's to refuse; the panel says so instead
    const key = this.definitionKey();
    // The same read already on its way — an Enter held down — is not asked again.
    if (this.inFlight && this.inFlight.key === key && this.inFlight.range === range) return;
    this.range.set(range);
    this.previewing.set(true);
    this.previewError.set(null);
    const run: PreviewRun = {
      req: { ...definitionOnly(draftToRequest(this.draft())), range },
      key, range, comparator: this.effectiveComparator(),
    };
    this.inFlight = run;
    this.previewRuns.next(run);
  }

  verdict(p: AlertPreviewResult): string { return previewVerdict(p); }
  /**
   * The history read every window of its range — so a partial one had windows read in part, not a
   * budget that ran out before the oldest. A range that is not a whole number of steps is read to
   * its last whole step, and says how much it covered, as one cut short does.
   */
  readWhole(h: AlertPreviewHistory): boolean { return h.coveredSeconds >= RANGE_SECONDS[h.range]; }

  // ── Saving ──────────────────────────────────────────────────────────────────

  save(): void {
    const d = this.draft();
    if (!d.name.trim() || this.saving()) return;
    this.saving.set(true);
    this.saveError.set(null);
    const req = draftToRequest(d);
    const op = d.id ? this.api.updateAlert(d.id, req) : this.api.createAlert(req);
    op.subscribe({
      next: () => { this.saving.set(false); this.leaving = true; void this.router.navigate(['/signals']); },
      error: (e: unknown) => {
        this.saving.set(false);
        this.saveError.set(ruleError(e) ?? { error: serverSentence(e) ?? 'The rule could not be saved.' });
      },
    });
  }

  sendTest(): void {
    const d = this.draft();
    if (!d.channels.length) { this.testStatus.set('Add a channel first'); return; }
    this.testStatus.set('Sending…');
    this.api.testAlert(draftToRequest(d)).subscribe({
      next: r => this.testStatus.set(`Test sent to ${r.sent} channel(s) — check they arrived`),
      error: (e: unknown) => this.testStatus.set(serverSentence(e) ?? 'Test failed'),
    });
  }

  // ── Formatting ──────────────────────────────────────────────────────────────

  durationsFor(current: number, allowZero: boolean): number[] {
    const list = DURATIONS.filter(s => allowZero || s > 0);
    return list.includes(current) ? list : [...list, current].sort((a, b) => a - b);
  }

  fmtDuration(s: number): string {
    if (s === 0) return 'off';
    return this.fmtSpan(s);
  }

  /** A length of time that may be none — "0 min", not "off". */
  fmtSpan(s: number): string {
    if (s === 0) return '0 min';
    if (s % 86400 === 0) return `${s / 86400} d`;
    if (s % 3600 === 0) return `${s / 3600} h`;
    if (s % 60 === 0) return `${s / 60} min`;
    return `${s} s`;
  }

  /**
   * A read stopped at its span limit, as the preview says it: by how many spans, how much of the
   * window they cover, and whether part of its data could not be read too — as the notification
   * writes it.
   */
  spansReadText(p: AlertPreviewResult): string {
    const cover = p.spansCoverSeconds != null ? `, its last ${coverText(p.spansCoverSeconds)}` : '';
    const unread = p.unreadData ? ', and part of its trace data could not be read' : '';
    return `By the newest ${fmtValue(p.spansRead)} spans of the window${cover}: it held more${unread}.`;
  }

  /**
   * A statistics read that could not place every span it counted, as the preview says it: how many,
   * as the notification writes it, and what a check does with a value read so.
   */
  outsideText(p: AlertPreviewResult): string {
    return `Up to ${fmtValue(p.outsideAtMost)} of the spans counted may have started outside the window: a value is decided only where `
      + `the threshold lies outside what they allow, and a check keeps the state of a rule or group it cannot decide.`;
  }
  quantileLabel(q: number): string { return quantileText(q); }

  fmtNum(v: number | null | undefined): string { return fmtValue(v); }
  fmtThreshold(v: number): string { return thresholdText(v); }
  /** A value with the rule's unit: "912 ms", "4.2 %"; a value of no number stays "—". */
  withUnit(text: string): string { return this.unit() && text !== '—' ? `${text} ${this.unit()}` : text; }

  cmpLabel(c: AlertComparator): string { return this.comparators.find(x => x.v === c)?.label ?? c; }

  /**
   * The comparison the preview's "Now" line states, of the condition it was read with: the rule's
   * when the value fires, its opposite when it does not — "3 < 5 → ok", never "3 ≥ 5 → ok".
   */
  nowComparator(p: AlertPreviewResult): AlertComparator {
    const c = this.previewComparator();
    return p.value == null || p.wouldFire ? c : OPPOSITE[c];
  }
}

// The words under the filter of a rule made from the Traces page's Filter mode (filterModeNote), as
// the design canvas has them («Алерты», Alerts-from-traces).
const COUNTS_TRACES = 'This rule counts traces, as the Traces page lists them: it reads each trace\'s root span.';
const ERROR_BESIDE = 'The page also lists a trace in which another span failed and the root did not; this rule does not count it.';
const okBeside = (status: string) =>
  `The page leaves out a trace in which another span failed and the root is ${status}; this rule counts it.`;
const countsServiceSpans = (service: string) =>
  'The Traces page lists traces: by their root span\'s name, duration and HTTP code, and by a service or an error on any of '
  + `their spans. This rule counts the spans of “${service}” that meet every condition themselves.`;
const COUNTS_SPANS = 'The Traces page\'s filter lists traces — by their root span\'s name, duration and HTTP code, and by a service '
  + 'or an error on any of their spans. This rule counts spans, each of which meets every condition on its own.';

/** The 400 of a validate call or a save — the parser's message and the part of the rule it is about. */
function ruleError(e: unknown): AlertRuleError | null {
  if (!(e instanceof HttpErrorResponse) || e.status !== 400) return null;
  const body = typeof e.error === 'string' ? safeJson(e.error) : e.error;
  if (body && typeof body === 'object' && typeof body.error === 'string')
    return { error: body.error, field: body.field ?? null };
  return typeof e.error === 'string' && e.error ? { error: e.error } : null;
}

function checkError(e: unknown): CheckState {
  const r = ruleError(e);
  return r ? { state: 'error', error: r.error, field: r.field ?? null } : { state: 'idle' };
}

function safeJson(text: string): any {
  try { return JSON.parse(text); } catch { return null; }
}

/** A name for a rule made from a page: what it watches, briefly. */
function nameFor(filter: string, measure: string | null = null, keys: string[] = [], all = 'all events'): string {
  const what = filter.trim() ? filter.trim() : all;
  const short = what.length > 48 ? what.slice(0, 47) + '…' : what;
  return `${measure && measure !== 'count' ? measure + ' of ' : ''}${short}${keys.length ? ' by ' + keys.join(', ') : ''}`;
}
