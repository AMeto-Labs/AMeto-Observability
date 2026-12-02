import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { Subject, catchError, concat, distinctUntilChanged, map, of, switchMap, timer } from 'rxjs';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { ViewPermission } from '../../../core/models/auth.model';
import { MayLeave } from '../../../core/guards/may-leave.guard';
import {
  AlertComparator, AlertDraft, AlertMeasureKind, AlertPreviewResult, AlertRuleError, AlertRuleUpsertRequest,
  AlertSeverity, AlertSource, PreviewRange, TraceMetricKind,
} from '../../../core/models/alert.model';
import { FilterFieldComponent } from '../../../shared/components/filter-field/filter-field';
import { SuggestInputDirective } from '../../../shared/suggest/suggest-input.directive';
import { serverSentence, unavailableMessage } from '../../../shared/utils/unavailable';
import { BUILTIN_SUGGESTIONS } from '../../events/store/events-filter.util';
import { RuleChannelsComponent } from '../rule-channels/rule-channels';
import {
  MAX_GROUPS_LIMIT, RuleDraft, blankDraft, clampGroups, definitionOnly, draftToRequest, fmtThreshold as thresholdText,
  fmtValue, measureText, previewVerdict, ruleToDraft,
} from '../rule-draft';
import { RuleChart, ruleChart, suggestThreshold } from './rule-chart';

/** The validate call's verdict on the rule's definition, shown under the field it is about. */
type CheckState =
  | { state: 'idle' }
  | { state: 'checking' }
  | { state: 'ok'; query: string | null }
  | { state: 'error'; error: string; field: string | null };

/** One read of the preview: what was asked, and with which condition — the verdict it comes back with is that condition's. */
interface PreviewRun {
  req: AlertRuleUpsertRequest;
  key: string;
  range: PreviewRange;
  comparator: AlertComparator;
}

/** Group-by keys a notification may carry without a second thought: the built-in fields, not a property's values. */
const BUILTIN_KEYS = new Set(['@service', 'ServiceName', 'service.name', '@l', 'Level']);

/** Each comparison's opposite: what holds of a value the rule's condition does not hold of. */
const OPPOSITE: Record<AlertComparator, AlertComparator> = {
  GreaterThan: 'LessOrEqual', GreaterOrEqual: 'LessThan', LessThan: 'GreaterOrEqual', LessOrEqual: 'GreaterThan',
};

/** The durations the condition offers, in seconds. */
const DURATIONS = [0, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 21600, 43200, 86400];

/**
 * A rule on a page of its own (design canvas, «Алерты»): what to watch in the language of its
 * source's page — the Logs page's own filter field for a log rule — what to compute, how to
 * split it, the condition and the channels; beside it, the preview — the rule's value now and
 * replayed over a range, read by the server exactly as a check reads it.
 *
 * <p>Reached from the rule list (<code>/signals/rules/:id</code>, <code>/signals/rules/new</code>)
 * and from the Logs page's Alert button, which passes what the list shows: the server takes a
 * search or a <code>select</code> apart into filter, measure and group-by, so nothing here reads a
 * filter by rules of its own.</p>
 */
@Component({
  selector: 'app-rule-editor',
  imports: [FormsModule, LucideAngularModule, RouterLink, FilterFieldComponent, SuggestInputDirective, RuleChannelsComponent],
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
  readonly aggregations = ['last', 'avg', 'min', 'max', 'sum', 'rate', 'increase', 'quantile'];
  readonly traceMetrics: TraceMetricKind[] = ['ErrorRatePct', 'P50Ms', 'P95Ms', 'P99Ms', 'SpanCount'];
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
  readonly fromLogs   = signal(false);
  /** A Logs table with several value columns: the ones the rule could watch. */
  readonly columns    = signal<AlertDraft['measures']>([]);
  readonly propNames  = signal<string[]>([]);
  readonly newKey     = signal('');

  readonly check        = signal<CheckState>({ state: 'idle' });
  readonly range        = signal<PreviewRange>('24h');
  readonly preview      = signal<AlertPreviewResult | null>(null);
  readonly previewError = signal<string | null>(null);
  readonly previewing   = signal(false);
  /** The read the preview on screen came from — it goes stale when the rule changes. */
  private readonly previewed = signal<PreviewRun | null>(null);
  /** The read on its way; a new one replaces it, and the one before is cancelled. */
  private inFlight: PreviewRun | null = null;
  private readonly previewRuns = new Subject<PreviewRun>();
  readonly saving     = signal(false);
  readonly saveError  = signal<AlertRuleError | null>(null);
  readonly testStatus = signal('');

  /** What the filter field suggests: the language's words, then the properties the store has seen. */
  readonly suggestions = computed(() => [...BUILTIN_SUGGESTIONS, ...this.propNames()]);
  /** Property names alone — for the measure's property and the group-by keys. */
  readonly keySuggestions = computed(() => ['@service', '@l', ...this.propNames()]);

  readonly isLog         = computed(() => this.draft().source === 'Log');
  readonly isSplit       = computed(() => this.isLog() && this.draft().groupBy.length > 0);
  readonly needsProperty = computed(() => this.draft().measureKind !== 'Count');
  readonly effectiveComparator = computed<AlertComparator>(() => this.isLog() && this.draft().noData ? 'LessThan' : this.draft().comparator);
  readonly effectiveThreshold  = computed(() => this.isLog() && this.draft().noData ? 1 : +this.draft().threshold);
  readonly firesAbove    = computed(() => this.effectiveComparator() === 'GreaterThan' || this.effectiveComparator() === 'GreaterOrEqual');
  readonly title         = computed(() => this.draft().name.trim() || (this.isNew() ? 'New rule' : 'Rule'));
  readonly kindLabel     = computed(() =>
    `${this.draft().source}${this.isSplit() ? (this.draft().perGroup ? ' · per group' : ' · worst group') : ''}`);
  readonly measureLabel  = computed(() => measureText(this.draft().measureKind, this.draft().measureProperty || '…'));
  /** Р4: a key's values go into the notifications; a property other than a built-in field is worth a word. */
  readonly keysCarryData = computed(() => this.draft().groupBy.some(k => !BUILTIN_KEYS.has(k)));
  /** A metric rule's label filters as the Metrics page writes them: <code>k=v, k2=v2</code>. */
  readonly labelsText    = computed(() => Object.entries(this.draft().labels ?? {}).map(([k, v]) => `${k}=${v}`).join(', '));
  /** The groups past the threshold in the window read now — all of them, as the server counted, not only the ones it listed. */
  readonly pastNow       = computed(() => {
    const p = this.preview();
    return p?.groupsPast ?? p?.groups?.filter(g => g.wouldFire).length ?? 0;
  });
  /** The comparison the preview on screen was read with — not the draft's, which may have changed since. */
  readonly previewComparator = computed(() => this.previewed()?.comparator ?? this.effectiveComparator());

  readonly fieldError = (field: string) => computed(() => {
    const c = this.check();
    return c.state === 'error' && (c.field ?? 'filter') === field ? c.error : null;
  });
  readonly filterError   = this.fieldError('filter');
  readonly measureError  = this.fieldError('measure');
  readonly groupByError  = this.fieldError('groupBy');

  /** What the validate call and the preview depend on; the preview goes stale when it changes. */
  private readonly definitionKey = computed(() => {
    const d = this.draft();
    return JSON.stringify([
      d.source, d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData, d.perGroup, d.maxGroups,
      d.metric, d.aggregation, d.quantile, d.service, d.traceMetric, d.windowSeconds, d.forSeconds,
      d.threshold, d.comparator,
    ]);
  });
  readonly previewStale = computed(() => this.preview() !== null && this.previewed()?.key !== this.definitionKey());

  /** The part of a log rule the server's parser checks — filter, measure, keys; null: nothing to check. */
  private readonly validationKey = computed(() => {
    const d = this.draft();
    return d.source === 'Log' && this.canSave()
      ? JSON.stringify([d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData])
      : null;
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

  /** What the draft was when it was loaded — what leaving the page would lose is the difference. */
  private baseline: string | null = null;
  /** Saved: the page is left on purpose. */
  private leaving = false;

  constructor() {
    // The server's parser, a moment after typing stops: the same checks a save makes, with nothing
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
                map(r => ({ state: 'ok', query: r.query ?? null }) as CheckState),
                catchError((e: unknown) => of(checkError(e)))))))),
      takeUntilDestroyed(),
    ).subscribe(c => this.check.set(c));

    // One preview in flight. A new read — another range, Enter again, "read it again" — cancels
    // the one before, and so does leaving the page: the request is aborted and the server stops
    // reading, giving back the search slot a history check holds. An answer that arrives is
    // always the answer to the last read asked for.
    this.previewRuns.pipe(
      switchMap(run => this.api.previewAlert(run.req).pipe(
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
    // Property names are read from the log store: asked only by someone who may view logs.
    if (this.auth.can(ViewPermission.Logs))
      this.api.getPropertyNames().subscribe({ next: p => this.propNames.set(p), error: () => {} });

    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isNew.set(false);
      this.api.getAlert(id).subscribe({
        next: r => { this.draft.set(ruleToDraft(r)); this.ready(); },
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
    if (qp.get('from') !== 'logs') { this.ready(); return; }

    this.fromLogs.set(true);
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

  /** Loaded: a log rule's value is read at once — the editor opens on what the rule would see. */
  private ready(): void {
    this.loading.set(false);
    this.baseline = JSON.stringify(draftToRequest(this.draft()));
    if (this.isLog()) this.runPreview();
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

  setSource(source: AlertSource): void {
    const from = this.draft().source;
    if (from === source) return;
    // A log rule's split keys are properties, a metric rule's group-by keys are label names:
    // neither means anything to the other, and a metric rule has no field to remove them in.
    this.patch(from === 'Log' || source === 'Log' ? { source, groupBy: [], perGroup: true } : { source });
    this.preview.set(null);
    this.previewError.set(null);
  }

  /** The dead-man's switch counts: turned on, it takes the measure back to a count, which the server requires. */
  setNoData(on: boolean): void {
    this.patch(on ? { noData: true, measureKind: 'Count', measureProperty: '' } : { noData: false });
  }

  setMeasure(kind: AlertMeasureKind): void {
    this.patch({ measureKind: kind, measureProperty: kind === 'Count' ? '' : this.draft().measureProperty });
  }

  pickColumn(i: number): void {
    const c = this.columns()[i];
    if (c) this.patch({ measureKind: c.kind, measureProperty: c.property ?? '' });
  }

  addKey(): void {
    const k = this.newKey().trim();
    const keys = this.draft().groupBy;
    if (!k || keys.includes(k) || keys.length >= 4) return;
    this.patch({ groupBy: [...keys, k] });
    this.newKey.set('');
  }

  removeKey(k: string): void { this.patch({ groupBy: this.draft().groupBy.filter(x => x !== k) }); }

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

  fmtNum(v: number | null | undefined): string { return fmtValue(v); }
  fmtThreshold(v: number): string { return thresholdText(v); }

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

/** A name for a rule made from the Logs page: what it watches, briefly. */
function nameFor(filter: string, measure: string | null = null, keys: string[] = []): string {
  const what = filter.trim() ? filter.trim() : 'all events';
  const short = what.length > 48 ? what.slice(0, 47) + '…' : what;
  return `${measure && measure !== 'count' ? measure + ' of ' : ''}${short}${keys.length ? ' by ' + keys.join(', ') : ''}`;
}
