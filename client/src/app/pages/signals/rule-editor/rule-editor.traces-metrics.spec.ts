import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { Observable, of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { AlertPreviewResult, AlertRule, AlertRuleUpsertRequest, AlertValidation } from '../../../core/models/alert.model';
import { MetricCatalogDto } from '../../../core/models/metric.model';
import { RuleEditorComponent } from './rule-editor';

const wait = (ms: number) => new Promise(r => setTimeout(r, ms));

const CATALOG: MetricCatalogDto[] = [
  { name: 'http_latency', type: 'Histogram', unit: 'ms', labelKeys: ['route', 'env', 'pod'], cardinality: 1234, lastSeenMs: 0 },
];

const TQL_BROKEN = '{ status = }';
const TQL_SAYS = "Expected a value after '=' at position 11";

/** A trace rule saved before TraceQL rules: a service and a statistic. */
const LEGACY: AlertRule = {
  id: 'r2', name: 'Checkout p95', enabled: true, severity: 'Warning', source: 'Trace',
  comparator: 'GreaterOrEqual', threshold: 500, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, service: 'check"out', traceMetric: 'P95Ms', channels: [],
};

/**
 * The rule editor for trace and metric rules, against a stubbed API: what the Traces and Metrics
 * pages hand it, the TraceQL parser's word under a filter it refuses, the road the server names,
 * a read stopped at its span limit, a rule of the old kind written as TraceQL, and the label
 * filter and split of a metric rule.
 */
describe('the rule editor, for trace and metric rules', () => {
  let previews: AlertRuleUpsertRequest[];
  let validated: AlertRuleUpsertRequest[];
  let updates: [string, AlertRuleUpsertRequest][];

  function setup(params: Record<string, string>, query: Record<string, string>,
                 opts: { rule?: AlertRule; api?: Partial<ApiService> } = {}) {
    previews = []; validated = []; updates = [];
    const api: Partial<ApiService> = {
      getPropertyNames: () => of([]),
      getMetricCatalog: () => of(CATALOG),
      getAlert: () => opts.rule ? of(opts.rule) : throwError(() => new HttpErrorResponse({ status: 404 })),
      // The server names the road (AlertEvaluator.TraceRoadOf); here a filter of spans reads them.
      previewAlert: (req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> => {
        previews.push(req);
        return of({ value: 3, threshold: 1, wouldFire: true, road: req.source === 'Trace' ? (req.filter ? 'spans' : 'stats') : undefined, scanned: 40 });
      },
      validateAlert: (req: AlertRuleUpsertRequest): Observable<AlertValidation> => {
        validated.push(req);
        if (req.filter === TQL_BROKEN)
          return throwError(() => new HttpErrorResponse({ status: 400, error: { error: TQL_SAYS, field: 'filter' } }));
        return of({ ok: true as const, query: null, road: req.source === 'Trace' ? (req.filter ? 'spans' : 'stats') : null });
      },
      updateAlert: (id: string, req: AlertRuleUpsertRequest) => { updates.push([id, req]); return of(opts.rule!); },
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(true), can: () => true } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap(params), queryParamMap: convertToParamMap(query) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(RuleEditorComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    return { fixture, ed: fixture.componentInstance, el };
  }

  const text = (e: Element | null | undefined) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
  const tqlInput = (el: HTMLElement) => el.querySelector('input[aria-label="TraceQL filter"]') as HTMLInputElement | null;
  function type(input: HTMLInputElement, value: string): void {
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  // ── From the Traces page ──────────────────────────────────────────────────

  it('takes the Traces page\'s search as typed, counts its spans and reads them at once', async () => {
    const q = '{ service = "checkout" && name = "GET /pay" }';
    const { fixture, ed, el } = setup({}, { from: 'traces', q, inexact: 'GET /pay' });
    await fixture.whenStable();
    fixture.detectChanges();

    const d = ed.draft();
    expect([d.source, d.legacyTrace, d.filter, d.measureKind, d.groupBy, d.perGroup]).toEqual(['Trace', false, q, 'Count', [], true]);
    expect([...el.querySelectorAll('.pill')].map(text)).toContain('from Traces');
    expect(tqlInput(el)!.value).toBe(q);
    expect(previews.length).toBe(1);
    expect(previews[0]).toMatchObject({ source: 'Trace', filter: q, measure: { kind: 'Count', property: null }, channels: [] });
    expect([previews[0].service, previews[0].traceMetric]).toEqual([undefined, undefined]);

    // The Filter mode matched the name as a part, in any case; TraceQL compares it whole.
    const warn = text(el.querySelector('.inexact'));
    expect(warn).toContain('containing “GET /pay”');
    expect(warn).toContain('name = "GET /pay"');
  });

  it('starts from every span when the Traces page had no search', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces' });
    await wait(400);   // past the check: no word on an empty filter while it is being checked
    fixture.detectChanges();
    expect([ed.draft().filter, ed.draft().name]).toEqual(['', 'all spans']);
    expect(el.querySelector('.inexact')).toBeNull();
    expect(previews[0]).toMatchObject({ source: 'Trace', filter: '', measure: { kind: 'Count', property: null } });
    expect(el.textContent).toContain('The filter is empty: every span of the window. Read from the per-service statistics.');
  });

  // ── TraceQL: the parser's word, and the road ─────────────────────────────────

  it('shows the TraceQL parser\'s word under a filter it refuses, and the road the server names for one it takes', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces' });
    const on = () => [...el.querySelectorAll('.road.on')].map(text);
    await wait(400);   // the check waits for typing to stop
    fixture.detectChanges();

    expect(validated.at(-1)).toMatchObject({ source: 'Trace', filter: '', measure: { kind: 'Count', property: null }, channels: [] });
    expect(on()).toHaveLength(1);
    expect(on()[0]).toContain('From the per-service statistics');
    expect(el.textContent).toContain('This rule is read from the per-service statistics.');

    type(tqlInput(el)!, TQL_BROKEN);
    fixture.detectChanges();
    expect(ed.road()).toBeNull();   // not the road of the text before
    expect(on()).toEqual([]);
    await wait(400);
    fixture.detectChanges();
    expect(text(el.querySelector('.field-msg.bad'))).toContain(TQL_SAYS);
    expect(tqlInput(el)!.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('.filter-frame.bad')).not.toBeNull();
    expect(ed.tracesQuery()).toBeNull();   // nothing to open in Traces

    type(tqlInput(el)!, '{ status = error }');
    await wait(400);
    fixture.detectChanges();
    expect(on()[0]).toContain('From the spans');
    expect(ed.tracesQuery()).toBe('{ status = error }');
  });

  it('says a read stopped at its span limit decides only what a floor can: a count, not an error rate', async () => {
    const capped: AlertPreviewResult = {
      value: 10_000, threshold: 5_000, wouldFire: true, road: 'spans', scanned: 10_000, spansRead: 10_000,
      partial: true, partialReason: 'by the newest 10,000 spans of the window',
    };
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => {
        previews.push(req);
        return of(req.measure?.kind === 'Count' ? capped : { ...capped, value: null, wouldFire: false });
      },
    } });
    fixture.detectChanges();
    const line = () => text(el.querySelector('.spans-read'));

    expect(line()).toContain('By the newest 10,000 spans of the window: it held more.');
    expect(line()).toContain('The count read this way is a floor.');
    await wait(400);   // the search to open in Traces is shown once the filter is checked
    fixture.detectChanges();
    expect(el.textContent).toContain('Read 10,000 spans for this window (capped).');

    ed.setMeasure('ErrorRate');
    ed.runPreview();
    fixture.detectChanges();
    expect(previews.at(-1)!.measure).toEqual({ kind: 'ErrorRate', property: null });
    expect(line()).toContain('decides nothing: no verdict');
    expect(text(el.querySelector('.pv-now'))).toContain('→ no verdict');
  });

  it('shows a read stopped at its span limit as a check acts on it: no group past, a history read in part', () => {
    const reason = 'only the newest 10,000 spans of the window were read';
    const history = (coveredSeconds: number, partialReason: string): AlertPreviewResult['history'] => ({
      range: '24h', stepSeconds: 600, points: [], groups: [], firings: 0, firingSeconds: 0,
      coveredSeconds, partial: true, partialReason, busy: false, median: null, p95: null, peak: null,
    });
    // As the server answers a p95 split by route over a window that held more than it read.
    let answer: AlertPreviewResult = {
      value: null, threshold: 500, wouldFire: false, road: 'spans', scanned: 10_000, spansRead: 10_000,
      partial: true, partialReason: reason,
      groups: [
        { id: 'a', key: ['/a'], label: '/a', value: null, wouldFire: false },
        { id: 'b', key: ['/b'], label: '/b', value: null, wouldFire: false },
      ],
      groupsFound: 2, groupsPast: 0, history: history(86_400, reason),
    };
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); return of(answer); },
    } });
    fixture.detectChanges();
    const tile = () => text([...el.querySelectorAll('.tile')].find(t => t.textContent?.includes('Past the threshold now')));

    expect(text(el.querySelector('.pv-now'))).toContain('→ no verdict');
    expect(tile()).toBe('Past the threshold now no verdict');
    expect([...el.querySelectorAll('.groups .g-row:not(.g-hdr)')].map(r => [text(r.querySelector('.g-key')), text(r.querySelector('.num-col'))]))
      .toEqual([['/a', '—'], ['/b', '—']]);
    expect(el.querySelectorAll('.groups .pill.bad').length).toBe(0);
    // Every window of the range was read: the history was not cut short, some windows were read in part.
    expect(text(el.querySelector('.history-part'))).toBe(
      `Every window was read, some in part — ${reason}: a point there shows only what a check could decide.`);

    // A budget that ran out before the oldest window: how much of the range was read.
    answer = { ...answer, history: history(7_200, 'the search budget ran out') };
    ed.runPreview();
    fixture.detectChanges();
    expect(text(el.querySelector('.history-part'))).toBe('Covered 2 h of 24h — the search budget ran out.');

    // A count's floor past the threshold decides: its groups are past, as the server counted them.
    answer = { ...answer, value: 6_000, wouldFire: true, groupsPast: 1,
      groups: [{ id: 'a', key: ['/a'], label: '/a', value: 6_000, wouldFire: true }, { id: 'b', key: ['/b'], label: '/b', value: null, wouldFire: false }] };
    ed.runPreview();
    fixture.detectChanges();
    expect(tile()).toBe('Past the threshold now 1 of 2');
    expect(el.querySelectorAll('.groups .pill.bad').length).toBe(1);
  });

  // ── A trace rule saved before TraceQL rules ───────────────────────────────────

  it('shows a trace rule saved before TraceQL rules as it was, and writes it as TraceQL on request', async () => {
    const { fixture, ed, el } = setup({ id: 'r2' }, {}, { rule: LEGACY });
    await wait(400);
    fixture.detectChanges();

    expect(el.querySelector('.legacy-note')).not.toBeNull();
    expect(tqlInput(el)).toBeNull();
    expect(validated.at(-1)).toMatchObject({ source: 'Trace', service: 'check"out', traceMetric: 'P95Ms' });
    expect(validated.at(-1)!.measure).toBeUndefined();
    expect(previews[0]).toMatchObject({ service: 'check"out', traceMetric: 'P95Ms' });
    expect(el.textContent).toContain('This rule is read from the per-service statistics.');

    const rewrite = [...el.querySelectorAll<HTMLButtonElement>('.legacy-note button')].find(b => b.textContent?.includes('Write it as TraceQL'))!;
    rewrite.click();
    fixture.detectChanges();
    const d = ed.draft();
    // The service has a double quote: TraceQL has no escapes, so it is quoted with another quote.
    expect([d.legacyTrace, d.filter, d.measureKind, d.groupBy]).toEqual([false, `{ service = 'check"out' }`, 'P95', []]);
    expect(tqlInput(el)).not.toBeNull();

    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    ed.save();
    const [id, req] = updates[0];
    expect(id).toBe('r2');
    expect(req).toMatchObject({ source: 'Trace', filter: `{ service = 'check"out' }`, measure: { kind: 'P95', property: null } });
    expect([req.service, req.traceMetric]).toEqual([undefined, undefined]);
  });

  it('keeps what each source watched while another is tried, and gives it back on return', () => {
    const { ed } = setup({}, {});
    ed.patch({ filter: "@l = 'Error'", measureKind: 'Avg', measureProperty: 'Elapsed', groupBy: ['RequestPath'] });

    ed.setSource('Trace');
    const t = () => { const d = ed.draft(); return [d.filter, d.measureKind, d.measureProperty, d.groupBy]; };
    expect(t()).toEqual(['', 'Count', '', []]);   // a log filter is not TraceQL, a property not an attribute
    ed.patch({ filter: '{ status = error }', measureKind: 'P95', groupBy: ['.http.route'] });

    ed.setSource('Log');
    expect(t()).toEqual(["@l = 'Error'", 'Avg', 'Elapsed', ['RequestPath']]);
    ed.setSource('Trace');
    expect(t()).toEqual(['{ status = error }', 'P95', '', ['.http.route']]);
  });

  // ── From the Metrics page ─────────────────────────────────────────────────────

  it('takes the Metrics page\'s builder as it was — metric, aggregation, label filter, split — one alert per group', async () => {
    const { fixture, ed, el } = setup({}, {
      from: 'metrics', metric: 'http_latency', agg: 'quantile', q: '0.99', gb: 'route', filters: 'env=prod|staging',
    });
    await fixture.whenStable();
    fixture.detectChanges();

    const d = ed.draft();
    expect([d.source, d.metric, d.aggregation, d.quantile, d.labels, d.groupBy, d.perGroup]).toEqual(
      ['Metric', 'http_latency', 'quantile', 0.99, { env: 'prod|staging' }, ['route'], true]);
    expect(d.name).toBe('quantile(http_latency) · env=prod|staging by route');
    expect([...el.querySelectorAll('.pill')].map(text)).toContain('from Metrics');
    expect(previews[0]).toMatchObject({
      source: 'Metric', metric: 'http_latency', aggregation: 'quantile', quantile: 0.99,
      labels: { env: 'prod|staging' }, groupBy: ['route'], perGroup: true,
    });
    expect((el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement).value).toBe('env=prod|staging');
    expect(el.textContent).toContain('1,234 series in all · labels: route, env, pod');

    // The split is the metric's labels, as the Metrics page's group-by chips.
    const chips = () => [...el.querySelectorAll<HTMLButtonElement>('[aria-label="Split by a label"] button')];
    expect(chips().map(c => [text(c), c.getAttribute('aria-pressed')])).toEqual([['route', 'true'], ['env', 'false'], ['pod', 'false']]);
    chips()[2].click();
    chips()[0].click();
    fixture.detectChanges();
    expect(ed.draft().groupBy).toEqual(['pod']);
    expect(chips().map(c => c.getAttribute('aria-pressed'))).toEqual(['false', 'false', 'true']);

    // "Open in Metrics" opens the same query at the page's own address.
    expect(ed.metricsParams()).toEqual({ metric: 'http_latency', agg: 'quantile', q: '0.99', gb: 'pod', filters: 'env=prod|staging' });
  });

  it('reads a label filter as the Metrics page does, keeps the text as typed, and checks what it parses to', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'max' });
    await fixture.whenStable();
    fixture.detectChanges();

    type(el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement, ' env = prod , route=/a=b, junk');
    expect(ed.draft().labels).toEqual({ env: 'prod', route: '/a=b' });
    expect(ed.labelsInput()).toBe(' env = prod , route=/a=b, junk');
    await wait(400);
    expect(validated.at(-1)).toMatchObject({ source: 'Metric', metric: 'http_latency', aggregation: 'max', labels: { env: 'prod', route: '/a=b' } });
    expect(validated.at(-1)!.quantile).toBeUndefined();
  });

  it('reads no metric rule before it names a metric, and says when the store has not seen the one named', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(previews).toEqual([]);

    ed.patch({ metric: 'http_latency_typo' });
    fixture.detectChanges();
    expect(el.textContent).toContain('No metric of this name has been seen yet');
  });

  it('shows a stored metric rule\'s label filter as the Metrics page writes it', async () => {
    const rule: AlertRule = {
      ...LEGACY, id: 'r3', source: 'Metric', service: undefined, metric: 'http_latency', aggregation: 'max',
      labels: { env: 'prod', route: '/a' }, groupBy: ['pod'], perGroup: true,
    };
    const { fixture, el } = setup({ id: 'r3' }, {}, { rule });
    await fixture.whenStable();
    fixture.detectChanges();
    expect((el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement).value).toBe('env=prod, route=/a');
    expect(previews[0]).toMatchObject({ labels: { env: 'prod', route: '/a' }, groupBy: ['pod'], perGroup: true });
  });
});
