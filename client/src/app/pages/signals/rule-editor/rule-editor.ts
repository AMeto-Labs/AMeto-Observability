import { ExpressionComponent } from '../../../shared/components/expression';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, signal, viewChild, viewChildren,
} from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { EMPTY, Observable, Subject, catchError, concat, distinctUntilChanged, filter, map, of, switchMap, take, timer } from 'rxjs';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { ViewPermission } from '../../../core/models/auth.model';
import { MetricCatalogDto } from '../../../core/models/metric.model';
import { MayLeave } from '../../../core/guards/may-leave.guard';
import {
  AlertComparator, AlertDraft, AlertMeasureKind, AlertPreviewHistory, AlertPreviewResult, AlertReadRoad, AlertRule, AlertRuleError,
  AlertRuleUpsertRequest, AlertSeverity, AlertSource, PreviewRange, ProposedRule, TraceMetricKind,
} from '../../../core/models/alert.model';
import { FilterFieldComponent } from '../../../shared/components/filter-field/filter-field';
import { SuggestInputDirective } from '../../../shared/suggest/suggest-input.directive';
import { serverSentence, unavailableMessage } from '../../../shared/utils/unavailable';
import { msToLocal } from '../../../shared/utils/time-range';
import {
  NO_FILTERS, TRACEQL_KEYS, TRACEQL_TOKENS, TRACEQL_WORD, TRACE_HTTP_STATUSES, TraceFilterFields, filtersFromParams, filtersToParams, ruleNameFromFilters,
  searchWords, tqlString, traceqlFromFilters, windowForMinimum,
} from '../../../shared/utils/traceql';
import { groupByParam, metricFiltersText, parseMetricFilters, unparsedMetricFilters } from '../../../shared/utils/metric-filters';
import { BUILTIN_SUGGESTIONS } from '../../events/store/events-filter.util';
import { RuleChannelsComponent } from '../rule-channels/rule-channels';
import {
  MAX_GROUPS_LIMIT, QUANTILES, RuleDraft, TRACE_MEASURES, blankDraft, clampGroups, definitionOnly, draftToRequest,
  fieldsOfSearch, fmtAgo, fmtCover as coverText, fmtThreshold as thresholdText, fmtValue, isTraceCount, isTraceQuery, measureText, metricQueryText, previewVerdict,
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
  askedAt: number;
}

/** The page a rule was started from: its Alert button hands over what the page showed. */
type FromPage = 'Logs' | 'Traces' | 'Metrics';

/** What one source watches — a log filter is not TraceQL, a property is not a span attribute or a label. */
type SourceFields = Pick<RuleDraft, 'filter' | 'measureKind' | 'measureProperty' | 'groupBy' | 'perGroup' | 'noData' | 'traceSearch'>;

/** What a trace rule in TraceQL watches. */
type TraceQLFields = Pick<RuleDraft, 'filter' | 'measureKind' | 'groupBy' | 'perGroup'>;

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
 * source's page — the Logs page's filter field for a log rule, the Traces page's fields or its TraceQL
 * for a trace rule, the Metrics page's metric and label filter for a metric rule — what to compute, how to
 * split it, the condition and the channels; beside it, the preview — the rule's value now and
 * replayed over a range, read by the server exactly as a check reads it.
 *
 * <p>Reached from the rule list (<code>/signals/rules/:id</code>, <code>/signals/rules/new</code>)
 * and from the Alert button of the Logs, Traces and Metrics pages, which pass what the page shows.
 * <code>/signals/drafts/:draftId</code> opens it on a rule an AI assistant proposes: approved, it goes
 * into force as the page shows it; rejected, it is gone.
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
  readonly traceqlWord = TRACEQL_WORD;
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
  /** The draft of an AI assistant the page is open on, until an admin decides; null for any other rule. */
  readonly proposed   = signal<ProposedRule | null>(null);
  /** A Logs table with several value columns: the ones the rule could watch. */
  readonly columns    = signal<AlertDraft['measures']>([]);
  readonly propNames  = signal<string[]>([]);
  /** The services that have sent traces lately, for someone who may view them. */
  readonly services   = signal<readonly string[]>([]);
  /**
   * The bounds of a duration whose field holds text that is no number ("5e"). The draft has no bound then, and
   * the rule is not sent anywhere.
   */
  private readonly unread = signal<{ readonly minMs?: boolean; readonly maxMs?: boolean }>({});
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
  /**
   * What a trace rule watched in Filter and in TraceQL before it was switched to the other — given back on
   * return.
   */
  private fieldsAside: TraceFilterFields | null = null;
  private traceqlAside: TraceQLFields | null = null;
  /**
   * The window that a long minimum duration set, and the one it stands for — given back when there is no such
   * minimum any more.
   */
  private widened: { to: number; from: number } | null = null;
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
  /**
   * A trace rule set by the fields of the Traces page's Filter mode, which counts the traces that the page
   * lists for them.
   */
  readonly isTraceCount  = computed(() => isTraceCount(this.draft()));
  readonly isSplit       = computed(() => (this.isLog() || this.isTraceQL() || this.isMetric()) && this.draft().groupBy.length > 0);
  readonly needsProperty = computed(() => this.isLog() && this.draft().measureKind !== 'Count');
  /** The value is a count of what the window holds: a group with none of it is at 0. */
  readonly countsEvents  = computed(() => (this.isLog() || this.isTraceQL()) && this.draft().measureKind === 'Count');
  readonly effectiveComparator = computed<AlertComparator>(() => this.isLog() && this.draft().noData ? 'LessThan' : this.draft().comparator);
  readonly effectiveThreshold  = computed(() => this.isLog() && this.draft().noData ? 1 : +this.draft().threshold);
  readonly firesAbove    = computed(() => this.effectiveComparator() === 'GreaterThan' || this.effectiveComparator() === 'GreaterOrEqual');
  readonly title         = computed(() => this.draft().name.trim() || (this.isNew() ? 'New rule' : 'Rule'));
  readonly kindLabel     = computed(() => this.isTraceCount() ? 'Traces'
    : `${this.draft().source}${this.isSplit() ? (this.draft().perGroup ? ' · per group' : ' · worst group') : ''}`);
  readonly measureLabel  = computed(() => this.isTraceQL()
    ? traceMeasureText(this.draft().measureKind)
    : measureText(this.draft().measureKind, this.draft().measureProperty || '…'));
  /** The unit of the value: a trace rule's ms or %, none for the rest. */
  readonly unit = computed(() => {
    const d = this.draft();
    if (this.isTraceQL()) return traceMeasureUnit(d.measureKind);
    if (this.isTraceCount()) return '';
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
  /** The services the menu offers, the rule's own among them: it may have sent nothing lately. */
  readonly serviceChoices = computed(() => {
    const own = this.draft().traceSearch?.service;
    return own && !this.services().includes(own) ? [...this.services(), own] : this.services();
  });
  readonly httpStatuses = TRACE_HTTP_STATUSES;
  /** The bound that is no number, as its field is called; null when there is none. */
  readonly unreadBound = computed(() => this.unread().minMs ? 'Min ms' : this.unread().maxMs ? 'Max ms' : null);

  /** Under a window that is as long as a long minimum duration needs, and under one that no such trace fits in: why. */
  readonly windowNote = computed(() => {
    const d = this.draft();
    const min = d.traceSearch?.minMs ?? null;
    if (min === null) return null;
    const isTwice = d.windowSeconds === windowForMinimum(min);
    if (!isTwice && d.windowSeconds * 1000 > min) return null;
    const shown = min % 1000 === 0 ? this.fmtSpan(min / 1000) : `${String(min)} ms`;
    return `${isTwice ? 'Twice' : 'No longer than'} the minimum duration, ${shown}: `
      + 'a trace counts only once its root span has ended, and one longer than the window never does.';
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
  readonly searchError      = this.fieldError('traceSearch');

  /** What the validate call and the preview depend on; the preview goes stale when it changes. */
  private readonly definitionKey = computed(() => {
    const d = this.draft();
    return JSON.stringify([
      d.source, d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData, d.perGroup, d.maxGroups,
      d.metric, d.aggregation, d.quantile, d.labels, d.traceSearch, d.legacyTrace, d.service, d.traceMetric, d.windowSeconds, d.forSeconds,
      d.threshold, d.comparator,
    ]);
  });
  readonly previewStale = computed(() => this.preview() !== null && this.previewed()?.key !== this.definitionKey());

  /**
   * The part of a rule the server checks — a log rule's filter, measure and keys; a TraceQL rule's filter,
   * measure and keys; the fields of one that counts traces; a metric rule's aggregation, label filter and keys;
   * a trace rule saved before TraceQL rules, for its road. Null: nothing to check.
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
      default:
        if (d.traceSearch) return this.unreadBound() ? null : JSON.stringify([d.source, 'traces', d.traceSearch]);
        return d.legacyTrace
          ? JSON.stringify([d.source, 'legacy', d.service, d.traceMetric])
          : JSON.stringify([d.source, d.filter, d.measureKind, d.groupBy, d.perGroup]);
    }
  });

  /** Drawn against the draft's own condition — moving the threshold moves the line and the shading at once. */
  readonly chart = computed<RuleChart | null>(() =>
    ruleChart(this.preview()?.history ?? null, this.effectiveThreshold(), this.effectiveComparator(), this.isTraceCount() ? 'traces' : 'value'));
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
   * What the preview on screen counted, for a rule that counts traces: the search in words, how many traces it
   * found in what length of time, and the address of the Traces page that lists them — the same fields over the
   * same time, by the server's clock where the history says it.
   */
  readonly tracesCounted = computed(() => {
    const p = this.preview(), run = this.previewed();
    if (!p || !run?.req.traceSearch) return null;
    const fields = fieldsOfSearch(run.req.traceSearch);
    const end = Date.parse(p.history?.points.at(-1)?.at ?? '') || run.askedAt;
    return {
      words: searchWords(fields).join(' · ') || 'all traces',
      traces: p.value ?? p.atLeast ?? null,
      windowSeconds: run.req.windowSeconds,
      // To whole seconds, as the page's own fields: none of the time that was read is left out.
      params: { ...filtersToParams(fields), range: 'custom', cfrom: msToLocal(end - run.req.windowSeconds * 1000), cto: msToLocal(end + 999) },
    };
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

    // The services of the menu: asked once, and only for a rule that has it.
    toObservable(this.isTraceCount).pipe(
      filter(has => has && this.auth.can(ViewPermission.Traces)),
      take(1),
      switchMap(() => this.api.getLatency(new Date(Date.now() - SERVICES_SEEN_DAYS * 86_400_000).toISOString())),
      takeUntilDestroyed(),
    ).subscribe({
      next: rows => this.services.set(rows.map(r => r.service).filter(Boolean).sort((a, b) => a.localeCompare(b))),
      error: () => {},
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

    const draftId = this.route.snapshot.paramMap.get('draftId');
    if (draftId) { this.loadProposed(draftId); return; }

    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isNew.set(false);
      this.api.getAlert(id).subscribe({
        next: r => this.show(r),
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

  /** A rule the server holds, in the fields. */
  private show(r: AlertRule): void {
    this.draft.set(ruleToDraft(r));
    this.labelsInput.set(metricFiltersText(r.labels));
    this.labelsTyped.set(false);
    this.ready();
  }

  private loadProposed(id: string): void {
    this.isNew.set(false);
    const failed = (why: string) => { this.loadError.set(why); this.loading.set(false); };
    if (!this.canSave()) { failed('The drafts of AI assistants are an admin\'s to decide.'); return; }
    this.api.getProposedRules().subscribe({
      next: list => {
        const found = list.find(p => p.id === id);
        if (!found) { failed('There is no such draft any more: it has been approved or rejected.'); return; }
        this.proposed.set(found);
        this.show(found.rule);
      },
      error: (e: unknown) => failed(serverSentence(e) ?? 'The draft could not be loaded.'),
    });
  }

  /**
   * The Traces page's search. In Filter mode its fields, and the rule counts the traces the page lists for
   * them. In TraceQL the query as typed — the server's parser reads it here as it does there — counted until
   * another measure is chosen. An address with a query is TraceQL whatever mode it names: a release before this
   * one wrote the fields as one.
   */
  private fromTraces(qp: { get(name: string): string | null }): void {
    this.fromPage.set('Traces');
    const filter = (qp.get('q') ?? '').trim();
    const traceSearch = qp.get('mode') === 'filter' && !filter ? filtersFromParams(qp) : null;
    this.patch({
      source: 'Trace', legacyTrace: false, traceSearch, filter, measureKind: 'Count', measureProperty: '', groupBy: [], perGroup: true,
      name: madeName({ traceSearch, filter }), windowSeconds: this.windowFor(traceSearch?.minMs ?? null),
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
   * Another source: what the one before watched — its filter, measure and keys — is kept aside and given back
   * on return; the new one starts from what it had, or from nothing — Traces as its page does, in Filter. A log
   * filter is not TraceQL, and a property is neither a span attribute nor a label.
   */
  setSource(source: AlertSource): void {
    const d = this.draft();
    if (d.source === source) return;
    this.stash.set(d.source, {
      filter: d.filter, measureKind: d.measureKind, measureProperty: d.measureProperty,
      groupBy: d.groupBy, perGroup: d.perGroup, noData: d.noData, traceSearch: d.traceSearch,
    });
    const next = this.stash.get(source) ?? {
      filter: '', measureKind: 'Count', measureProperty: '', groupBy: [], perGroup: true, noData: false, traceSearch: source === 'Trace' ? NO_FILTERS : null,
    };
    // The window that a minimum duration has made longer is for that duration alone.
    this.patch({ source, ...next, windowSeconds: this.windowFor(next.traceSearch?.minMs ?? null) });
    this.watchesAnew();
  }

  /**
   * The two ways the Traces page searches: by its fields, where a rule counts the traces the page lists, and in
   * TraceQL, where it measures spans. What the other way watched is kept aside and given back on return.
   * TraceQL that nobody has written yet starts as near to the fields as it comes.
   */
  setTraceMode(mode: 'filter' | 'traceql'): void {
    const d = this.draft();
    if (mode === (d.traceSearch ? 'filter' : 'traceql')) return;
    let next: TraceQLFields & Pick<RuleDraft, 'traceSearch'>;
    if (d.traceSearch) {
      this.fieldsAside = d.traceSearch;
      next = { traceSearch: null, ...(this.traceqlAside ?? inTraceQL(d.traceSearch)) };
    } else {
      const traceSearch = this.fieldsAside ?? NO_FILTERS;
      const { filter, measureKind, groupBy, perGroup } = d;
      // Written for these fields and not touched since: written anew for what they are by the next time.
      const untouched = measureKind === 'Count' && !groupBy.length && filter === inTraceQL(traceSearch).filter;
      this.traceqlAside = untouched ? null : { filter, measureKind, groupBy, perGroup };
      next = { traceSearch, ...inTraceQL(NO_FILTERS) };
    }
    this.patch({ ...next, name: d.name === madeName(d) ? madeName(next) : d.name });
    this.watchesAnew();
  }

  /** The preview on screen, and one on its way, are of what the rule watched before. */
  private watchesAnew(): void {
    this.unread.set({});
    this.preview.set(null);
    this.previewError.set(null);
    this.previewed.set(null);
    this.inFlight = null;
    this.previewing.set(false);
    this.previewRuns.next(null);
  }

  /**
   * One of the Traces page's fields. A name made of them, and the window that a long minimum duration needs,
   * follow.
   */
  setSearch(change: Partial<TraceFilterFields>): void {
    const d = this.draft();
    if (!d.traceSearch) return;
    const traceSearch = { ...d.traceSearch, ...change };
    this.patch({
      traceSearch,
      name: d.name === madeName(d) ? madeName({ ...d, traceSearch }) : d.name,
      windowSeconds: 'minMs' in change ? this.windowFor(traceSearch.minMs) : d.windowSeconds,
    });
  }

  /**
   * A bound of the duration, as its field hands it over. That the field holds text which is no number only the
   * field knows: its value is null then.
   */
  setBound(bound: 'minMs' | 'maxMs', ms: number | null, field: HTMLInputElement): void {
    this.unread.update(u => ({ ...u, [bound]: field.validity.badInput }));
    this.setSearch({ [bound]: ms });
  }

  /**
   * The window for a minimum duration: the one the rule has, or had before such a minimum, and a longer one
   * where that minimum needs it (windowForMinimum).
   */
  private windowFor(minMs: number | null): number {
    const now  = this.draft().windowSeconds;
    const own  = this.widened?.to === now ? this.widened.from : now;
    const long = windowForMinimum(minMs) ?? 0;
    this.widened = long > own ? { to: long, from: own } : null;
    return Math.max(own, long);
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
    if (this.unreadBound()) return;   // said under the fields
    const key = this.definitionKey();
    // The same read already on its way — an Enter held down — is not asked again.
    if (this.inFlight && this.inFlight.key === key && this.inFlight.range === range) return;
    this.range.set(range);
    this.previewing.set(true);
    this.previewError.set(null);
    const run: PreviewRun = {
      req: { ...definitionOnly(draftToRequest(this.draft())), range },
      key, range, comparator: this.effectiveComparator(), askedAt: Date.now(),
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
    if (!d.name.trim() || this.saving() || this.unreadBound()) return;
    this.saving.set(true);
    this.saveError.set(null);
    const req = draftToRequest(d);
    const proposed = this.proposed();
    const op = proposed ? this.api.approveProposedRule(proposed.id, req) : d.id ? this.api.updateAlert(d.id, req) : this.api.createAlert(req);
    this.decide(op, 'The rule could not be saved.');
  }

  /** The draft is deleted, whatever has been changed in the fields. */
  reject(): void {
    const p = this.proposed();
    if (!p || this.saving() || !window.confirm(`Reject the draft "${p.rule.name}"? It will be deleted.`)) return;
    this.saving.set(true);
    this.saveError.set(null);
    this.decide(this.api.rejectProposedRule(p.id), 'The draft could not be rejected.');
  }

  /** Done, the page goes back to the rules; refused, it stays and says why. */
  private decide(op: Observable<unknown>, failed: string): void {
    op.subscribe({
      next: () => { this.saving.set(false); this.leaving = true; void this.router.navigate(['/signals']); },
      error: (e: unknown) => {
        this.saving.set(false);
        this.saveError.set(ruleError(e) ?? { error: serverSentence(e) ?? failed });
      },
    });
  }

  sendTest(): void {
    const d = this.draft();
    if (!d.channels.length) { this.testStatus.set('Add a channel first'); return; }
    this.testStatus.set('Sending…');
    this.api.testAlert(draftToRequest(d)).subscribe({
      next: r => this.testStatus.set(`Test sent to ${r.sent} channel(s) — check they arrived`
        + (r.unreadable ? `. Nothing was sent to ${r.unreadable}: a secret cannot be read` : '')),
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

  readonly fmtAgo = fmtAgo;
  /** Lengths of time added up: "18 h 30 min". */
  readonly fmtTotal = coverText;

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

/** How far back a service must have sent traces to be in the menu. */
const SERVICES_SEEN_DAYS = 30;

/** A name for a trace rule that nobody has named: what it watches, briefly. */
function madeName(d: Pick<RuleDraft, 'traceSearch' | 'filter'>): string {
  return d.traceSearch ? ruleNameFromFilters(d.traceSearch) : nameFor(d.filter, null, [], 'all spans');
}

/** A rule in TraceQL that goes on from the fields of the Filter mode. */
function inTraceQL(fields: TraceFilterFields): TraceQLFields {
  return { filter: traceqlFromFilters(fields), measureKind: 'Count', groupBy: [], perGroup: true };
}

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
