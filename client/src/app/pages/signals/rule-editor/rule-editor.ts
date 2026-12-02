import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { catchError, debounceTime, distinctUntilChanged, map, of, switchMap, tap } from 'rxjs';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import {
  AlertComparator, AlertDraft, AlertMeasureKind, AlertPreviewResult, AlertRuleError, AlertSeverity, AlertSource,
  PreviewRange, TraceMetricKind,
} from '../../../core/models/alert.model';
import { FilterFieldComponent } from '../../../shared/components/filter-field/filter-field';
import { SuggestInputDirective } from '../../../shared/suggest/suggest-input.directive';
import { serverSentence, unavailableMessage } from '../../../shared/utils/unavailable';
import { BUILTIN_SUGGESTIONS } from '../../events/store/events-filter.util';
import { RuleChannelsComponent } from '../rule-channels/rule-channels';
import {
  MAX_GROUPS_LIMIT, RuleDraft, blankDraft, clampGroups, draftToRequest, measureText, ruleToDraft,
} from '../rule-draft';
import { RuleChart, ruleChart, suggestThreshold } from './rule-chart';

/** The validate call's verdict on the rule's definition, shown under the field it is about. */
type CheckState =
  | { state: 'idle' }
  | { state: 'checking' }
  | { state: 'ok'; query: string | null }
  | { state: 'error'; error: string; field: string | null };

/** Group-by keys a notification may carry without a second thought: the built-in fields, not a property's values. */
const BUILTIN_KEYS = new Set(['@service', 'ServiceName', 'service.name', '@l', 'Level']);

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
})
export class RuleEditorComponent {
  private readonly api    = inject(ApiService);
  private readonly route  = inject(ActivatedRoute);
  private readonly router = inject(Router);
  /**
   * Rules are an admin's to write, and so are the calls that read for one — validate, draft,
   * preview (the server keeps all of them to admins). Anyone else sees the rule as it is stored.
   */
  readonly canSave = inject(AuthService).isAdmin;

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
  /** The definition the preview was made for — it goes stale when the rule changes. */
  private readonly previewedKey = signal<string | null>(null);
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
  /** The groups past the threshold in the window read now. */
  readonly pastNow       = computed(() => this.preview()?.groups?.filter(g => g.wouldFire).length ?? 0);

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
  readonly previewStale = computed(() => this.preview() !== null && this.previewedKey() !== this.definitionKey());

  /** The part of a log rule the server's parser checks — filter, measure, keys; null: nothing to check. */
  private readonly validationKey = computed(() => {
    const d = this.draft();
    return d.source === 'Log' && this.canSave()
      ? JSON.stringify([d.filter, d.measureKind, d.measureProperty, d.groupBy, d.noData])
      : null;
  });

  readonly chart = computed<RuleChart | null>(() =>
    ruleChart(this.preview()?.history ?? null, this.effectiveThreshold(), this.firesAbove()));
  readonly suggested = computed(() =>
    this.firesAbove() ? suggestThreshold(this.preview()?.history?.p95 ?? null) : null);
  /** The Logs page query the rule reads, as the server builds it — "Open in Logs" opens it there. */
  readonly logsQuery = computed(() => {
    const c = this.check();
    if (c.state === 'ok' && c.query) return c.query;
    return this.preview()?.query ?? (this.isLog() ? this.draft().filter : null);
  });

  constructor() {
    // The server's parser, a moment after typing stops: the same checks a save makes, with nothing read.
    toObservable(this.validationKey).pipe(
      distinctUntilChanged(),
      tap(key => this.check.set(key === null ? { state: 'idle' } : { state: 'checking' })),
      debounceTime(300),
      switchMap(key => key === null
        ? of<CheckState>({ state: 'idle' })
        : this.api.validateAlert(draftToRequest(this.draft())).pipe(
            map(r => ({ state: 'ok', query: r.query ?? null }) as CheckState),
            catchError((e: unknown) => of(checkError(e))))),
      takeUntilDestroyed(),
    ).subscribe(c => this.check.set(c));

    this.load();
  }

  // ── Loading ─────────────────────────────────────────────────────────────────

  private load(): void {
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

    const qp = this.route.snapshot.queryParamMap;
    if (qp.get('from') !== 'logs') { this.ready(); return; }

    this.fromLogs.set(true);
    const q = (qp.get('q') ?? '').trim();
    if (!q) { this.patch({ name: 'All events' }); this.ready(); return; }
    this.api.draftAlert(q).subscribe({
      next: dr => { this.applyDraft(dr); this.ready(); },
      // The page's query does not parse (a half-typed filter): it stays in the field, with the parser's word under it.
      error: () => { this.patch({ filter: q, name: nameFor(q) }); this.ready(); },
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
    if (this.isLog()) this.runPreview();
  }

  // ── Editing ─────────────────────────────────────────────────────────────────

  patch(p: Partial<RuleDraft>): void { this.draft.update(d => ({ ...d, ...p })); }

  setSource(source: AlertSource): void {
    this.patch({ source });
    this.preview.set(null);
    this.previewError.set(null);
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
    this.range.set(range);
    const key = this.definitionKey();
    this.previewing.set(true);
    this.previewError.set(null);
    this.api.previewAlert({ ...draftToRequest(this.draft()), range }).subscribe({
      next: p => {
        this.preview.set(p);
        this.previewedKey.set(key);
        this.previewing.set(false);
      },
      error: (e: unknown) => {
        this.previewing.set(false);
        this.preview.set(null);
        this.previewError.set(unavailableMessage(e) ?? serverSentence(e) ?? 'The preview failed.');
      },
    });
  }

  verdict(p: AlertPreviewResult): string {
    return p.value == null ? 'no data' : p.wouldFire ? 'WOULD FIRE' : 'ok';
  }

  // ── Saving ──────────────────────────────────────────────────────────────────

  save(): void {
    const d = this.draft();
    if (!d.name.trim() || this.saving()) return;
    this.saving.set(true);
    this.saveError.set(null);
    const req = draftToRequest(d);
    const op = d.id ? this.api.updateAlert(d.id, req) : this.api.createAlert(req);
    op.subscribe({
      next: () => { this.saving.set(false); void this.router.navigate(['/signals']); },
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
    if (s % 86400 === 0) return `${s / 86400} d`;
    if (s % 3600 === 0) return `${s / 3600} h`;
    if (s % 60 === 0) return `${s / 60} min`;
    return `${s} s`;
  }

  fmtNum(v: number | null | undefined): string {
    if (v == null) return '—';
    return Number.isInteger(v) ? v.toLocaleString('en-US') : v.toLocaleString('en-US', { maximumFractionDigits: 2 });
  }

  cmpLabel(c: AlertComparator): string { return this.comparators.find(x => x.v === c)?.label ?? c; }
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
