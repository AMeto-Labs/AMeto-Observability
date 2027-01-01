import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { Observable, Subject, finalize, of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import {
  AlertMeasureKind, AlertPreviewResult, AlertRule, AlertRuleUpsertRequest, AlertValidation, TraceMetricKind,
} from '../../../core/models/alert.model';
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

  function setup(params: Record<string, string>, query: Record<string, string | string[]>,
                 opts: { rule?: AlertRule; api?: Partial<ApiService> } = {}) {
    previews = []; validated = []; updates = [];
    const api: Partial<ApiService> = {
      getPropertyNames: () => of([]),
      getMetricCatalog: () => of(CATALOG),
      getAlert: () => opts.rule ? of(opts.rule) : throwError(() => new HttpErrorResponse({ status: 404 })),
      // The server names the road (AlertEvaluator.TraceRoadOf): here a filter reads its spans, and no
      // filter — a rule the statistics can answer — reads them or its spans; its preview read them.
      previewAlert: (req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> => {
        previews.push(req);
        return of({ value: 3, threshold: 1, wouldFire: true, road: req.source === 'Trace' ? (req.filter ? 'spans' : 'stats') : undefined, scanned: 40 });
      },
      validateAlert: (req: AlertRuleUpsertRequest): Observable<AlertValidation> => {
        validated.push(req);
        if (req.filter === TQL_BROKEN)
          return throwError(() => new HttpErrorResponse({ status: 400, error: { error: TQL_SAYS, field: 'filter' } }));
        return of({ ok: true as const, query: null, road: req.source === 'Trace' ? (req.filter ? 'spans' : 'statsOrSpans') : null });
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

  // The words under the filter, as the design canvas has them («Алерты», Alerts-from-traces).
  const COUNTS_TRACES = 'This rule counts traces, as the Traces page lists them: it reads each trace\'s root span.';
  const COUNTS_SPANS = "The Traces page's filter lists traces — by their root span's name, duration and HTTP code, and by a service or an "
    + 'error on any of their spans. This rule counts spans, each of which meets every condition on its own.';
  const ROOT_FIELDS = '{ nestedSetParent < 0 && name =~ ".*pay.*" && duration >= 200ms && .http.status_code >= 500 && .http.status_code < 600 }';

  it('completes a condition on an event in the filter, as the Traces page does', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' });
    await fixture.whenStable();
    fixture.detectChanges();
    const input = tqlInput(el)!;
    type(input, '{ event:');                               // with the colon no part of the word, any name would do behind it
    input.dispatchEvent(new KeyboardEvent('keydown', { ctrlKey: true, code: 'Space' }));
    await fixture.whenStable();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    expect([input.value, ed.draft().filter]).toEqual(['{ event:name', '{ event:name']);
  });

  it('takes the Traces page\'s search as typed, counts its spans and reads them at once', async () => {
    const q = '{ service = "checkout" && name =~ ".*GET /pay.*" }';
    const { fixture, ed, el } = setup({}, {
      from: 'traces', mode: 'filter', q, counts: 'spans', service: 'checkout', name: 'Traces: “GET /pay”, checkout' });
    await fixture.whenStable();
    fixture.detectChanges();

    const d = ed.draft();
    expect([d.source, d.legacyTrace, d.filter, d.measureKind, d.groupBy, d.perGroup]).toEqual(['Trace', false, q, 'Count', [], true]);
    expect([d.name, d.windowSeconds]).toEqual(['Traces: “GET /pay”, checkout', 300]);
    expect([...el.querySelectorAll('.pill')].map(text)).toContain('from Traces');
    expect(tqlInput(el)!.value).toBe(q);
    expect(previews.length).toBe(1);
    expect(previews[0]).toMatchObject({ source: 'Trace', filter: q, measure: { kind: 'Count', property: null }, channels: [] });
    expect([previews[0].service, previews[0].traceMetric]).toEqual([undefined, undefined]);

    // A service: the rule counts its spans, each meeting every condition itself, and the words name it.
    expect(text(el.querySelector('.filter-mode'))).toBe("The Traces page lists traces: by their root span's name, duration and HTTP code, "
      + 'and by a service or an error on any of their spans. This rule counts the spans of “checkout” that meet every condition themselves.');
    expect(el.querySelector('.window-note')).toBeNull();

    // Another service in the filter: the words name none, and say that the rule counts spans.
    type(tqlInput(el)!, '{ service = "web" && name =~ ".*GET /pay.*" }');
    fixture.detectChanges();
    expect(text(el.querySelector('.filter-mode'))).toBe(COUNTS_SPANS);
  });

  it('names a service with spaces around it as the filter holds it, as the list reads it', async () => {
    const q = '{ service = " checkout" && name =~ ".*pay .*" }';
    const { fixture, el } = setup({}, {
      from: 'traces', mode: 'filter', q, counts: 'spans', service: ' checkout', name: 'Traces: “pay ”,  checkout' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(text(el.querySelector('.filter-mode'))).toContain('This rule counts the spans of “ checkout” that meet every condition themselves.');
  });

  it('says that a rule of the root\'s fields counts the traces the list shows, while its filter asks for roots', async () => {
    const { fixture, ed, el } = setup({}, {
      from: 'traces', mode: 'filter', q: ROOT_FIELDS, counts: 'traces', name: 'Traces: “pay”, ≥ 200 ms, 5xx' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect([ed.draft().filter, ed.draft().name]).toEqual([ROOT_FIELDS, 'Traces: “pay”, ≥ 200 ms, 5xx']);
    expect(text(el.querySelector('.filter-mode'))).toBe(COUNTS_TRACES);

    type(tqlInput(el)!, '{ name =~ ".*pay.*" }');
    fixture.detectChanges();
    expect(text(el.querySelector('.filter-mode'))).toBe(COUNTS_SPANS);
  });

  it('says where a status beside the root\'s fields makes the rule\'s count and the list differ', async () => {
    for (const [status, words] of [
      ['Error', 'The page also lists a trace in which another span failed and the root did not; this rule does not count it.'],
      ['Ok',    'The page leaves out a trace in which another span failed and the root is OK; this rule counts it.'],
      ['Unset', 'The page leaves out a trace in which another span failed and the root is Unset; this rule counts it.'],
    ]) {
      const q = `{ nestedSetParent < 0 && status = ${status.toLowerCase()} && name =~ ".*pay.*" }`;
      const { fixture, el } = setup({}, { from: 'traces', mode: 'filter', q, counts: 'traces', status, name: `Traces: “pay”, ${status}` });
      fixture.detectChanges();
      expect([status, text(el.querySelector('.filter-mode'))]).toEqual([status, `${COUNTS_TRACES} ${words}`]);
      TestBed.resetTestingModule();
    }
  });

  it('says that the rule counts spans for a status alone, or no search, in the words it always had', async () => {
    for (const query of [{ q: '{ status = error }', status: 'Error' }, {}] as Record<string, string>[]) {
      const { fixture, ed, el } = setup({}, { from: 'traces', mode: 'filter', counts: 'spans', ...query });
      fixture.detectChanges();
      expect(text(el.querySelector('.filter-mode'))).toBe(COUNTS_SPANS);
      expect(ed.draft().name).toBe(query['q'] ? '{ status = error }' : 'all spans');
      TestBed.resetTestingModule();
    }
  });

  // An address from before this hand-over: the marks it named are gone, with the guesses they made.
  it('has no mark of a name taken whole, nor of a field left out, even from an address that names one', async () => {
    const { fixture, el } = setup({}, {
      from: 'traces', mode: 'filter', q: '{ service = "checkout" && name = "pay" }', inexact: 'pay', dropped: 'max,http' });
    fixture.detectChanges();
    expect([el.querySelector('.inexact'), el.querySelector('.dropped'), el.querySelector('.field-msg.warn')]).toEqual([null, null, null]);
    expect(text(el.querySelector('.filter-mode'))).toBe(COUNTS_SPANS);
  });

  // A span is counted by its start and arrives once it has ended: one longer than the window is never
  // counted live (AlertTraceRuleTests). Twice the minimum, up to a whole minute.
  it('widens the window for a long minimum duration, and says why while the window and the bound are the search\'s', async () => {
    const q = '{ nestedSetParent < 0 && duration >= 600000ms }';
    const { fixture, ed, el } = setup({}, { from: 'traces', mode: 'filter', q, counts: 'traces', min: '600000', name: 'Traces: ≥ 600000 ms' });
    await fixture.whenStable();
    fixture.detectChanges();
    const window = el.querySelector<HTMLSelectElement>('select[aria-label="Window"]')!;
    const WORDS = "Twice the Traces filter's minimum duration, 10 min: a span counts only once it has ended, and one longer than the window never does.";
    expect(ed.draft().windowSeconds).toBe(1200);
    expect(text(window.selectedOptions[0])).toBe('20 min');
    expect(text(el.querySelector('.window-note'))).toBe(WORDS);
    expect(previews[0]).toMatchObject({ windowSeconds: 1200 });

    ed.patch({ windowSeconds: 1800 });
    fixture.detectChanges();
    expect(el.querySelector('.window-note')).toBeNull();
    ed.patch({ windowSeconds: 1200 });
    fixture.detectChanges();
    expect(text(el.querySelector('.window-note'))).toBe(WORDS);

    type(tqlInput(el)!, '{ nestedSetParent < 0 && duration >= 700000ms }');
    fixture.detectChanges();
    expect(el.querySelector('.window-note')).toBeNull();
  });

  it('names a minimum as a length of time where it is whole seconds, and in milliseconds where not', async () => {
    for (const [min, seconds, shown] of [['200000', 420, '200 s'], ['150001.5', 360, '150001.5 ms'], ['3600000', 7200, '1 h']] as const) {
      const q = `{ nestedSetParent < 0 && duration >= ${min}ms }`;
      const { fixture, ed, el } = setup({}, { from: 'traces', mode: 'filter', q, counts: 'traces', min });
      fixture.detectChanges();
      expect([min, ed.draft().windowSeconds, text(el.querySelector('.window-note'))]).toEqual([min, seconds,
        `Twice the Traces filter's minimum duration, ${shown}: a span counts only once it has ended, and one longer than the window never does.`]);
      TestBed.resetTestingModule();
    }
  });

  it('keeps the window of a new rule for a minimum it holds twice, and for an address that is no Filter mode search', async () => {
    for (const query of [
      { from: 'traces', mode: 'filter', q: '{ nestedSetParent < 0 && duration >= 150000ms }', min: '150000' },
      { from: 'traces', mode: 'filter', q: '{ nestedSetParent < 0 }', min: 'abc' },
      { from: 'traces', q: '{ duration >= 600000ms }', min: '600000' },
    ] as Record<string, string>[]) {
      const { fixture, ed, el } = setup({}, query);
      fixture.detectChanges();
      expect([query, ed.draft().windowSeconds, el.querySelector('.window-note')]).toEqual([query, 300, null]);
      TestBed.resetTestingModule();
    }
  });

  it('starts from every span when the Traces page had no search', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces' });
    await wait(400);   // past the check: no word on an empty filter while it is being checked
    fixture.detectChanges();
    expect([ed.draft().filter, ed.draft().name]).toEqual(['', 'all spans']);
    expect(el.querySelector('.inexact')).toBeNull();
    expect(el.querySelector('.filter-mode')).toBeNull();   // a TraceQL search: the page's set and the rule's are the same spans
    expect(previews[0]).toMatchObject({ source: 'Trace', filter: '', measure: { kind: 'Count', property: null } });
    expect(el.textContent).toContain("The filter is empty: every span of the window. Read from the window's per-service statistics.");
  });

  // ── TraceQL: the parser's word, and the road ─────────────────────────────────

  it('shows the TraceQL parser\'s word under a filter it refuses, and the road the server names for one it takes', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces' });
    const on = () => [...el.querySelectorAll('.road.on')].map(text);
    await wait(400);   // the check waits for typing to stop
    fixture.detectChanges();

    expect(validated.at(-1)).toMatchObject({ source: 'Trace', filter: '', measure: { kind: 'Count', property: null }, channels: [] });
    // Read at once, from the statistics: the road that read took.
    expect(on()).toHaveLength(1);
    expect(on()[0]).toContain('From the per-service statistics');
    expect(on()[0]).toContain('measured by a count, error rate, percentile or max — reads them first: every span that started in the window, no span limit, nearly free.');
    // When the statistics cannot vouch for a window, and when the rule keeps them after all, each in one wording.
    expect(on()[0]).toContain('When they cannot vouch for the window — spans counted that may have started outside the window (a segment '
      + 'whose statistics an older release wrote, or more edge blocks than one read cuts), or part of the window they could not read — it reads its spans');
    expect(on()[0]).toContain("keeps the statistics when those cannot all be read: more than 10 000 spans in the window, data the store cannot read, "
      + "or a span read that ran out of the rule's 10 s. A value is then decided only where the threshold lies outside what the spans they could not place allow");
    expect(on()[0]).not.toContain('about 5 minutes');
    expect(el.textContent).toContain('This window was read from the per-service statistics: every span that started in it.');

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

  it('says a rule the statistics can answer is read from them or from its spans, and after a read which one it took', async () => {
    let road: 'spans' | 'stats' = 'stats';
    let canRead: 'spans' | 'statsOrSpans' = 'statsOrSpans';
    let unread = false;
    let outside = 0;
    const { fixture, ed, el } = setup({}, { from: 'traces' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> => {
        previews.push(req);
        return of({
          value: outside ? null : 3, threshold: 1, wouldFire: !outside, road, scanned: road === 'spans' ? 12 : undefined,
          ...(unread ? { partial: true, unreadData: true, partialReason: "part of the window's trace data could not be read" } : {}),
          // As the server answers it: the history's points said the same, so it is "partial" for them.
          ...(outside ? { outsideAtMost: outside, history: {
            range: '1h', stepSeconds: 60, points: [], groups: [], firings: 0, firingSeconds: 0, coveredSeconds: 3_600, partial: true,
            partialReason: 'up to 1,234 of the spans counted may have started outside the window', busy: false, median: null, p95: null, peak: null,
          } } : {}),
        });
      },
      validateAlert: (req: AlertRuleUpsertRequest): Observable<AlertValidation> => {
        validated.push(req);
        return of({ ok: true as const, query: null, road: canRead });
      },
    } });
    const on = () => [...el.querySelectorAll('.road.on b')].map(text);
    const note = () => text(el.querySelector('.road-note'));
    await wait(400);
    fixture.detectChanges();

    // Read at once: the statistics vouched for the window.
    expect(on()).toEqual(['From the per-service statistics']);
    expect(note()).toBe('This window was read from the per-service statistics: every span that started in it.');
    expect(el.querySelector('.stats-outside')).toBeNull();

    // Another filter, not read yet: either road, by what the statistics can vouch for.
    type(tqlInput(el)!, '{ service = "checkout" }');
    await wait(400);
    fixture.detectChanges();
    expect(ed.road()).toBe('statsOrSpans');
    expect(on()).toEqual(['From the spans', 'From the per-service statistics']);
    expect(note()).toBe('This rule is read from the per-service statistics, or from its spans when the statistics cannot vouch for the window — '
      + 'spans counted that may have started outside the window (a segment whose statistics an older release wrote, or more edge blocks '
      + 'than one read cuts), or part of the window they could not read — and one read takes them all.');

    // Read: the statistics could not vouch for it, and one span read took the window.
    road = 'spans';
    ed.runPreview();
    fixture.detectChanges();
    expect(on()).toEqual(['From the spans']);
    expect(note()).toBe('The per-service statistics could not vouch for this window, so it was read from its spans: one read took every one of them.');

    // Read: nor could the spans all be read — the statistics after all, saying what they could not place.
    road = 'stats';
    outside = 1_234;
    ed.runPreview();
    fixture.detectChanges();
    expect(on()).toEqual(['From the per-service statistics']);
    expect(text(el.querySelector('.q-box .hint'))).toBe("Read from the window's per-service statistics, with no span limit.");
    expect(note()).toBe('This window was read from the per-service statistics, which could not vouch for all of it: its spans could not all be '
      + "read either — more than 10 000 spans in the window, data the store cannot read, or a span read that ran out of the rule's 10 s.");
    expect(text(el.querySelector('.stats-outside'))).toBe('Up to 1,234 of the spans counted may have started outside the window: a value is decided '
      + 'only where the threshold lies outside what they allow, and a check keeps the state of a rule or group it cannot decide.');
    expect(text(el.querySelector('.pv-now'))).toContain('→ no verdict');   // not "no data": the window held spans
    const tile = [...el.querySelectorAll('.tile')].find(t => t.textContent?.includes('Past the threshold now'));
    expect(text(tile)).toBe('Past the threshold now no verdict');   // not "no": it may be past it

    // A read that could not open a segment on either ask stays on the spans: not "every one of them".
    road = 'spans';
    outside = 0;
    unread = true;
    ed.runPreview();
    fixture.detectChanges();
    expect(on()).toEqual(['From the spans']);
    expect(note()).toBe('The per-service statistics could not vouch for this window, so it was read from its spans — all but a part of them that could not be read.');
    expect(el.querySelector('.stats-outside')).toBeNull();

    // A rule the statistics cannot answer is read from its spans, before a read and after one: nothing of the statistics.
    canRead = 'spans';
    unread = false;
    type(tqlInput(el)!, '{ .http.route = "/pay" }');
    await wait(400);
    fixture.detectChanges();
    expect(ed.road()).toBe('spans');
    expect(on()).toEqual(['From the spans']);
    expect(note()).toBe('This rule is read from its spans.');
    ed.runPreview();
    fixture.detectChanges();
    expect(on()).toEqual(['From the spans']);
    expect(note()).toBe('This rule is read from its spans.');
  });

  it('says a read stopped at its span limit is a floor for a count, and for an error rate the value of the spans read', async () => {
    const capped: AlertPreviewResult = {
      value: 10_000, threshold: 5_000, wouldFire: true, road: 'spans', scanned: 10_000, spansRead: 10_000,
      partial: true, partialReason: 'only the newest 10,000 spans of the window were read',
    };
    let answer = (req: AlertRuleUpsertRequest): AlertPreviewResult =>
      req.measure?.kind === 'Count' ? capped : { ...capped, value: 100, threshold: 50 };
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); return of(answer(req)); },
    } });
    fixture.detectChanges();
    const line = () => text(el.querySelector('.spans-read'));

    expect(line()).toContain('By the newest 10,000 spans of the window: it held more.');
    expect(line()).toContain('The count read this way is a floor.');
    await wait(400);   // the search to open in Traces is shown once the filter is checked
    fixture.detectChanges();
    expect(el.textContent).toContain('Read 10,000 spans for this window (capped).');

    // The error rate of the newest spans is a value, and a check decides by it — both ways.
    ed.setMeasure('ErrorRate');
    ed.runPreview();
    fixture.detectChanges();
    expect(previews.at(-1)!.measure).toEqual({ kind: 'ErrorRate', property: null });
    expect(line()).toContain('The value is that of these spans, and a check decides by it.');
    expect(line()).not.toContain('floor');
    expect(text(el.querySelector('.pv-now'))).toContain('→ WOULD FIRE');

    // Trace data the store could not read: the same, by the spans it could.
    answer = () => ({ value: 40, threshold: 50, wouldFire: false, road: 'spans', scanned: 4_000,
      partial: true, partialReason: "part of the window's trace data could not be read" });
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toBe("By the spans that could be read: part of the window's trace data could not be read. "
      + 'The value is that of these spans, and a check decides by it.');
    expect(text(el.querySelector('.pv-now'))).toContain('→ ok');
  });

  it('says how much of the window the newest spans cover, and when none of them can have run as long as the threshold', () => {
    let answer: AlertPreviewResult = {
      value: 900, threshold: 500, wouldFire: true, road: 'spans', scanned: 10_000, spansRead: 10_000, spansCoverSeconds: 42.5,
      partial: true, partialReason: 'only the newest 10,000 spans of the window were read',
    };
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); return of(answer); },
    } });
    const line = () => text(el.querySelector('.spans-read'));
    ed.setMeasure('P95');
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toBe('By the newest 10,000 spans of the window, its last 42 s: it held more. '
      + 'The value is that of these spans, and a check decides by it.');

    // A threshold of a minute: no span read can have run that long — a p95 short of it is no verdict.
    ed.patch({ threshold: 60_000 });
    answer = { ...answer, value: null, threshold: 60_000, wouldFire: false, spansShorterThanThreshold: true };
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toBe('By the newest 10,000 spans of the window, its last 42 s: it held more. None of them can have run 60,000 ms '
      + "— each started after the point the read stopped at — so a value short of it decides nothing: a check keeps the rule's state.");
    expect(text(el.querySelector('.pv-now'))).toContain('→ no verdict');

    // A value past such a threshold is a verdict: a check fires by it, as on a whole read.
    answer = { ...answer, value: 61_500, wouldFire: true };
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toBe('By the newest 10,000 spans of the window, its last 42 s: it held more. None of them can have run 60,000 ms '
      + '— each started after the point the read stopped at — so a value short of it would decide nothing; this one is past it, '
      + 'and a check decides by it.');
    expect(line()).not.toContain("keeps the rule's state");

    // Below such a threshold is every span read: they decide nothing.
    answer = { ...answer, value: null, wouldFire: false };
    ed.patch({ comparator: 'LessThan' });
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toContain("so they decide nothing: a check keeps the rule's state.");

    // The read stopped at its limit and left part of the window's data unread too: both said.
    answer = { ...answer, spansShorterThanThreshold: undefined, unreadData: true,
      partialReason: "only the newest 10,000 spans of the window were read; part of the window's trace data could not be read" };
    ed.patch({ comparator: 'GreaterOrEqual', threshold: 500 });
    ed.runPreview();
    fixture.detectChanges();
    expect(line()).toBe('By the newest 10,000 spans of the window, its last 42 s: it held more, and part of its trace data could not be read. '
      + 'The value is that of these spans, and a check decides by it.');
  });

  it('shows a read stopped at its span limit as a check acts on it: a floor that proves nothing, a p95 of the spans read', () => {
    const reason = 'only the newest 10,000 spans of the window were read';
    const history = (coveredSeconds: number, partialReason: string): AlertPreviewResult['history'] => ({
      range: '24h', stepSeconds: 600, points: [], groups: [], firings: 0, firingSeconds: 0,
      coveredSeconds, partial: true, partialReason, busy: false, median: null, p95: null, peak: null,
    });
    // As the server answers a count of at least 20 000 split by route, over a window that held more
    // than it read: each group's floor is below 20 000, and proves nothing either way.
    let answer: AlertPreviewResult = {
      value: null, threshold: 20_000, wouldFire: false, road: 'spans', scanned: 10_000, spansRead: 10_000,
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
    expect([...el.querySelectorAll('.groups .g-key')].map(k => k.getAttribute('title'))).toEqual(['/a', '/b']);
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
    answer = { ...answer, value: 6_000, threshold: 5_000, wouldFire: true, groupsPast: 1,
      groups: [{ id: 'a', key: ['/a'], label: '/a', value: 6_000, wouldFire: true }, { id: 'b', key: ['/b'], label: '/b', value: null, wouldFire: false }] };
    ed.runPreview();
    fixture.detectChanges();
    expect(tile()).toBe('Past the threshold now 1 of 2');
    expect(el.querySelectorAll('.groups .pill.bad').length).toBe(1);

    // A p95 of the spans read is each group's value, past the threshold or not.
    ed.setMeasure('P95');
    answer = { ...answer, value: 900, threshold: 500, wouldFire: true, groupsPast: 1,
      groups: [{ id: 'a', key: ['/a'], label: '/a', value: 900, wouldFire: true }, { id: 'b', key: ['/b'], label: '/b', value: 300, wouldFire: false }] };
    ed.runPreview();
    fixture.detectChanges();
    expect(text(el.querySelector('.pv-now'))).toContain('→ WOULD FIRE');
    expect(tile()).toBe('Past the threshold now 1 of 2');
    expect([...el.querySelectorAll('.groups .g-row:not(.g-hdr)')].map(r => text(r.querySelector('.num-col'))))
      .toEqual(['900 ms', '300 ms']);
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
    expect(el.textContent).toContain('This window was read from the per-service statistics');

    expect(text(el.querySelector('.legacy-note'))).toContain('a window with no span then has no value, where this rule reads 0.');
    const rewrite = [...el.querySelectorAll<HTMLButtonElement>('.legacy-note button')].find(b => b.textContent?.includes('Write it as TraceQL'))!;
    rewrite.focus();
    rewrite.click();
    fixture.detectChanges();
    await fixture.whenStable();
    // The button went with the old form: the focus is in the filter that replaced it.
    expect(document.activeElement).toBe(tqlInput(el));
    const d = ed.draft();
    // The service has a double quote of its own, which would close the string: it is escaped.
    expect([d.legacyTrace, d.filter, d.measureKind, d.groupBy]).toEqual([false, '{ service = "check\\"out" }', 'P95', []]);
    expect(tqlInput(el)).not.toBeNull();

    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    ed.save();
    const [id, req] = updates[0];
    expect(id).toBe('r2');
    expect(req).toMatchObject({ source: 'Trace', filter: '{ service = "check\\"out" }', measure: { kind: 'P95', property: null } });
    expect([req.service, req.traceMetric]).toEqual([undefined, undefined]);
  });

  it('writes a service of the old kind as the rule holds it and the server reads it: spaces, backslashes and quotes kept', async () => {
    for (const [service, filter] of [
      ['checkout\\ ', '{ service = "checkout\\\\ " }'],
      // A service of spaces is that service: the server reads every service only for none.
      [' ', '{ service = " " }'],
      // All three kinds of quotes, and a backslash at the end: no string could hold either before.
      ['a"b\'c`d', '{ service = "a\\"b\'c`d" }'],
      ['checkout\\', '{ service = "checkout\\\\" }'],
    ]) {
      const { fixture, ed, el } = setup({ id: 'r2' }, {}, { rule: { ...LEGACY, service } });
      await fixture.whenStable();
      fixture.detectChanges();
      expect([...el.querySelectorAll('.legacy-note button')].some(b => b.textContent?.includes('Write it as TraceQL'))).toBe(true);
      ed.rewriteAsTraceQL();
      expect([ed.draft().legacyTrace, ed.draft().filter]).toEqual([false, filter]);
      TestBed.resetTestingModule();
    }
  });

  it('says nothing of a value lost when a span count is written as TraceQL: a count of no spans is 0 either way', async () => {
    const { fixture, el } = setup({ id: 'r2' }, {}, { rule: { ...LEGACY, traceMetric: 'SpanCount' } });
    await fixture.whenStable();
    fixture.detectChanges();
    const note = text(el.querySelector('.legacy-note'));
    expect(note).toContain('Write it as TraceQL to filter it further or split it by groups.');
    expect(note).not.toContain('no value');
  });

  it('keeps the focus in the split when the fourth key takes its field away, and leaves it where it went otherwise', async () => {
    const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' });
    fixture.detectChanges();
    const field = () => el.querySelector('.key-input') as HTMLInputElement | null;
    for (const k of ['service', 'name', '.http.route']) { ed.newKey.set(k); ed.addKey(); }
    fixture.detectChanges();
    field()!.focus();
    ed.newKey.set('kind');
    ed.addKey();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(field()).toBeNull();
    const removers = () => [...el.querySelectorAll<HTMLButtonElement>('.chip-x')];
    expect(removers()).toHaveLength(4);
    expect(document.activeElement).toBe(removers()[3]);

    // The fourth added as the field lost the focus: it went on, and stays where it went.
    ed.removeKey('kind');
    fixture.detectChanges();
    (document.activeElement as HTMLElement).blur();
    ed.newKey.set('kind');
    ed.addKey();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(document.activeElement).toBe(document.body);
  });

  it('drops a preview still on its way when the source changes: its answer is the source\'s before', () => {
    const answers = new Subject<AlertPreviewResult>();
    let cancelled = 0;
    const { fixture, ed, el } = setup({}, {}, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); return answers.pipe(finalize(() => cancelled++)); },
    } });
    fixture.detectChanges();
    expect([previews.length, ed.previewing()]).toEqual([1, true]);   // the log rule's read, asked on load

    ed.setSource('Trace');
    expect([ed.previewing(), cancelled]).toEqual([false, 1]);
    answers.next({ value: 3, threshold: 1, wouldFire: true });
    fixture.detectChanges();
    expect(ed.preview()).toBeNull();
    expect(el.querySelector('.pv-now')).toBeNull();
  });

  it('warns of the values a split sends by the built-in fields of the rule\'s own source', () => {
    const { fixture, ed, el } = setup({}, {});
    const warned = () => { fixture.detectChanges(); return el.textContent!.includes('The values of these keys go into the notifications'); };
    ed.patch({ groupBy: ['@service', 'Level'] });   // a log rule's built-in fields
    expect(warned()).toBe(false);
    ed.patch({ groupBy: ['name'] });                // a log property called name: its values
    expect(warned()).toBe(true);
    ed.setSource('Trace');
    ed.patch({ groupBy: ['service', 'name', 'status'] });   // a span's own fields
    expect(warned()).toBe(false);
    ed.patch({ groupBy: ['Level'] });               // no field of a span: an attribute's values
    expect(warned()).toBe(true);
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
    expect(ed.metricsParams()).toEqual({ metric: 'http_latency', agg: 'quantile', q: '0.99', by: ['pod'], filters: 'env=prod|staging' });
  });

  it('takes each key to group by the Metrics page hands over whole — a comma in it too — and the gb of an older address as written', async () => {
    const { fixture, ed } = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'max', by: ['region,zone', 'route'] });
    await fixture.whenStable();
    expect(ed.draft().groupBy).toEqual(['region,zone', 'route']);
    expect(ed.draft().name).toBe('max(http_latency) by region,zone, route');
    fixture.destroy();
    TestBed.resetTestingModule();

    const older = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'max', gb: 'region,route' });
    await older.fixture.whenStable();
    expect(older.ed.draft().groupBy).toEqual(['region', 'route']);
  });

  it('says what it left out of a label filter the Metrics page hands over, as of one typed', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'max', filters: 'env=prod, junk' });
    await fixture.whenStable();
    fixture.detectChanges();

    expect(ed.draft().labels).toEqual({ env: 'prod' });
    expect((el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement).value).toBe('env=prod, junk');
    expect(text(el.querySelector('.labels-left-out'))).toBe('Left out of the filter — each one is key=value: junk');
    expect(el.querySelector('.labels-unwritable')).toBeNull();
    expect(previews[0]).toMatchObject({ labels: { env: 'prod' } });
  });

  it('splits a metric rule by keys typed, more than one, when the store has not seen the metric\'s labels', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics', metric: 'not_in_catalog', agg: 'max' });
    await fixture.whenStable();
    fixture.detectChanges();
    const field = () => el.querySelector('input[aria-label="Split by a label"]') as HTMLInputElement | null;
    for (const k of ['route', 'env']) {
      expect(field()).not.toBeNull();
      ed.newKey.set(k);
      ed.addKey();
      fixture.detectChanges();
    }
    expect(ed.draft().groupBy).toEqual(['route', 'env']);
    expect(field()).not.toBeNull();   // a third may follow
    expect(el.querySelector('div[role="group"][aria-label="Split by a label"]')).toBeNull();
  });

  it('shows a stored aggregation in any case, and a quantile the editor does not offer, as they are', async () => {
    const rule: AlertRule = {
      ...LEGACY, id: 'r3', source: 'Metric', service: undefined, metric: 'http_latency', aggregation: 'Quantile', quantile: 0.999,
    };
    const { fixture, ed, el } = setup({ id: 'r3' }, {}, { rule });
    await fixture.whenStable();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(ed.draft().aggregation).toBe('quantile');
    const select = (label: string) => [...el.querySelectorAll('label.fld')]
      .find(l => l.querySelector('span')?.textContent === label)!.querySelector('select') as HTMLSelectElement;
    expect([...select('Aggregation').options].map(text)).toEqual(['last', 'avg', 'min', 'max', 'sum', 'rate', 'increase', 'quantile']);
    expect(text(select('Aggregation').selectedOptions[0])).toBe('quantile');
    expect([...select('Quantile').options].map(text)).toEqual(['p50', 'p90', 'p95', 'p99', 'p99.9']);
    expect(text(select('Quantile').selectedOptions[0])).toBe('p99.9');
    expect(previews[0]).toMatchObject({ aggregation: 'quantile', quantile: 0.999 });
  });

  it('reads a label filter as the Metrics page does, keeps the text as typed, and checks what it parses to', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'max' });
    await fixture.whenStable();
    fixture.detectChanges();

    type(el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement, ' env = prod , route=/a=b, junk');
    expect(ed.draft().labels).toEqual({ env: 'prod', route: '/a=b' });
    fixture.detectChanges();
    expect(text(el.querySelector('.labels-left-out'))).toBe('Left out of the filter — each one is key=value: junk');
    expect(ed.labelsInput()).toBe(' env = prod , route=/a=b, junk');
    await wait(400);
    expect(validated.at(-1)).toMatchObject({ source: 'Metric', metric: 'http_latency', aggregation: 'max', labels: { env: 'prod', route: '/a=b' } });
    expect(validated.at(-1)!.quantile).toBeUndefined();
  });

  it('reads and checks no metric rule before it names a metric, and says what one the store has not seen reads', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics' });
    await fixture.whenStable();
    fixture.detectChanges();
    await wait(400);
    expect([previews, validated]).toEqual([[], []]);   // the server refuses a rule with no metric; a save says so

    ed.patch({ metric: 'http_latency_typo' });
    fixture.detectChanges();
    expect(text(el.querySelector('.metric-unseen'))).toBe('No metric of this name has been seen yet: until it arrives, the rule reads 0.');
    ed.patch({ groupBy: ['route'] });
    fixture.detectChanges();
    expect(text(el.querySelector('.metric-unseen'))).toBe('No metric of this name has been seen yet: until it arrives, the rule has no groups.');
    // By its worst group, the rule reads the metric as one: 0, as with no keys.
    ed.patch({ perGroup: false });
    fixture.detectChanges();
    expect(text(el.querySelector('.metric-unseen'))).toBe('No metric of this name has been seen yet: until it arrives, the rule reads 0.');
    await wait(400);
    expect(validated.at(-1)).toMatchObject({ source: 'Metric', metric: 'http_latency_typo' });
  });

  it('finds a metric the store has seen by its name in any case, as the engine reads it', async () => {
    const { fixture, ed, el } = setup({}, { from: 'metrics' });
    await fixture.whenStable();
    ed.patch({ metric: ' HTTP_Latency ' });
    fixture.detectChanges();

    expect(el.querySelector('.metric-unseen')).toBeNull();
    expect(text(el.querySelector('.field-msg.ok'))).toContain('labels: route, env, pod');
    const chips = el.querySelector('div[role="group"][aria-label="Split by a label"]');
    expect([...chips!.querySelectorAll('button')].map(text)).toEqual(['route', 'env', 'pod']);
  });

  it('takes the metric spelled as the rule spells it when the store has seen it in two cases, else the first', async () => {
    const twice: MetricCatalogDto[] = [
      { name: 'http_latency', type: 'Histogram', unit: 'ms', labelKeys: ['route'], cardinality: 1, lastSeenMs: 0 },
      { name: 'HTTP_LATENCY', type: 'Gauge',     unit: 's',  labelKeys: ['pod'],   cardinality: 1, lastSeenMs: 0 },
    ];
    const { fixture, ed } = setup({}, { from: 'metrics' }, { api: { getMetricCatalog: () => of(twice) } });
    await fixture.whenStable();
    for (const [metric, keys] of [['HTTP_LATENCY', ['pod']], ['http_latency', ['route']], ['Http_Latency', ['route']]] as const) {
      ed.patch({ metric });
      expect(ed.labelKeys()).toEqual(keys);
    }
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
    expect(el.querySelector('.labels-left-out')).toBeNull();
    expect(el.querySelector('.labels-unwritable')).toBeNull();
  });

  it('says a stored label filter holds what the field cannot write, reads it as saved, and lets an edit rewrite it', async () => {
    const rule: AlertRule = {
      ...LEGACY, id: 'r3', source: 'Metric', service: undefined, metric: 'http_latency', aggregation: 'max',
      labels: { tags: 'a,b', env: '', route: '/a' },
    };
    const { fixture, ed, el } = setup({ id: 'r3' }, {}, { rule });
    await fixture.whenStable();
    fixture.detectChanges();
    const input = el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement;

    // Written back as the Metrics page writes it, which reads as other pairs: no pair was typed, none left out.
    expect(input.value).toBe('tags=a,b, env=, route=/a');
    expect(el.querySelector('.labels-left-out')).toBeNull();
    expect([...el.querySelectorAll('.labels-unwritable code')].map(text)).toEqual(['tags=a,b', 'env=']);
    expect(text(el.querySelector('.labels-unwritable'))).toBe(
      'The saved filter holds what this field cannot write — tags=a,b; env= — and the rule reads it as saved; editing the field rewrites it.');
    expect(previews[0]).toMatchObject({ labels: { tags: 'a,b', env: '', route: '/a' } });

    // No link to the Metrics page: its filter would read those pairs as others, and show another query.
    const link = () => [...el.querySelectorAll('.q-box a')].find(a => text(a).includes('Open in Metrics')) ?? null;
    await wait(0);
    fixture.detectChanges();
    expect(link()).toBeNull();
    expect(text(el.querySelector('.metrics-unlinked'))).toBe(
      'Not opened on the Metrics page: its label filter cannot hold tags=a,b; env= as the rule reads it, so it would show another query.');

    // An edit: the field's own reading, and what it leaves out of what was typed — and the link again.
    type(input, 'tags=a,b, env=, route=/b');
    fixture.detectChanges();
    expect(ed.draft().labels).toEqual({ tags: 'a', route: '/b' });
    expect(el.querySelector('.labels-unwritable')).toBeNull();
    expect(text(el.querySelector('.labels-left-out'))).toBe('Left out of the filter — each one is key=value: b, env=');
    expect(link()).not.toBeNull();
    expect(el.querySelector('.metrics-unlinked')).toBeNull();
  });

  it('opens the Metrics page for a key to group by with a comma in it, each key whole in a by of its own', async () => {
    const rule: AlertRule = {
      ...LEGACY, id: 'r4', source: 'Metric', service: undefined, metric: 'http_latency', aggregation: 'max',
      groupBy: ['region,zone', 'route'], perGroup: true,
    };
    const { fixture, ed, el } = setup({ id: 'r4' }, {}, { rule });
    await fixture.whenStable();
    await wait(0);
    fixture.detectChanges();
    const link = () => [...el.querySelectorAll<HTMLAnchorElement>('.q-box a')].find(a => text(a).includes('Open in Metrics')) ?? null;
    expect(link()).not.toBeNull();
    expect(el.querySelector('.metrics-unlinked')).toBeNull();
    expect(ed.metricsParams().by).toEqual(['region,zone', 'route']);
    const href = new URL(link()!.href, 'http://x').searchParams;
    expect(href.getAll('by')).toEqual(['region,zone', 'route']);
    expect(href.has('gb')).toBe(false);

    // A label pair the field cannot write withholds it, and is the one thing said.
    ed.patch({ labels: { tags: 'a,b' } });
    fixture.detectChanges();
    expect(link()).toBeNull();
    expect(text(el.querySelector('.metrics-unlinked'))).toBe(
      'Not opened on the Metrics page: its label filter cannot hold tags=a,b as the rule reads it, so it would show another query.');
  });

  // ── Leaving, refusals, and the rules of the old kind ──────────────────────

  it('asks before leaving a stored trace or metric rule only once something in it changed', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const cases: [AlertRule, (ed: RuleEditorComponent) => void][] = [
      [LEGACY, ed => ed.rewriteAsTraceQL()],
      [{ ...LEGACY, filter: '{ status = error }', measure: { kind: 'P95', property: null }, groupBy: ['service'], perGroup: true },
        ed => ed.patch({ groupBy: [] })],
      // Stored before the server trimmed the metric and lowered the aggregation: read as the same rule.
      [{ ...LEGACY, id: 'r3', source: 'Metric', service: undefined, metric: ' http_latency ', aggregation: 'Quantile', quantile: 0.999,
         labels: { env: 'prod', route: '/pay' }, groupBy: ['route'], perGroup: true },
        ed => ed.patch({ quantile: 0.99 })],
    ];
    for (const [rule, change] of cases) {
      const { fixture, ed } = setup({ id: rule.id }, {}, { rule });
      await fixture.whenStable();
      fixture.detectChanges();
      expect([rule.id, rule.source, ed.mayLeave()]).toEqual([rule.id, rule.source, true]);   // opened, nothing changed: nothing to ask
      change(ed);
      expect([rule.id, rule.source, ed.mayLeave()]).toEqual([rule.id, rule.source, false]);  // asked, and the answer was to stay
      TestBed.resetTestingModule();
    }
    expect(confirm).toHaveBeenCalledTimes(cases.length);
  });

  it('shows the server\'s word when it refuses a preview, and no value of the read before', async () => {
    const cases: [number, string | null, string][] = [
      [503, null, 'The server cannot answer this right now (503). Try again shortly.'],
      [503, 'Reading the rule\'s spans took longer than a check may spend on one rule. A narrower filter or a shorter window reads fewer spans.',
            'Reading the rule\'s spans took longer than a check may spend on one rule. A narrower filter or a shorter window reads fewer spans.'],
      [400, 'range is one of 1h, 6h, 24h and 7d.', 'range is one of 1h, 6h, 24h and 7d.'],
    ];
    for (const [status, said, shown] of cases) {
      let calls = 0;
      const previewAlert = (req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> => {
        previews.push(req);
        return ++calls === 1
          ? of({ value: 3, threshold: 1, wouldFire: true, road: 'spans', scanned: 40 })
          : throwError(() => new HttpErrorResponse({ status, error: said === null ? null : { error: said } }));
      };
      const { fixture, ed, el } = setup({}, { from: 'traces', q: '{ status = error }' }, { api: { previewAlert } });
      await fixture.whenStable();
      expect(ed.preview()?.value).toBe(3);

      ed.runPreview();   // read it again: refused
      fixture.detectChanges();
      expect(previews).toHaveLength(2);
      expect([...el.querySelectorAll('.field-msg.bad')].map(text)).toEqual([shown]);
      expect(ed.preview()).toBeNull();   // the value before is not shown as this read's
      TestBed.resetTestingModule();
    }
  });

  it('shows the server\'s word on a definition under the field it names', async () => {
    let field = '';
    const validateAlert = (req: AlertRuleUpsertRequest): Observable<AlertValidation> => {
      validated.push(req);
      return throwError(() => new HttpErrorResponse({ status: 400, error: { error: `Refused: ${field}.`, field } }));
    };
    const metric = setup({}, { from: 'metrics', metric: 'http_latency', agg: 'quantile', q: '0.95', gb: 'route' }, { api: { validateAlert } });
    await metric.fixture.whenStable();
    const labelInput = () => metric.el.querySelector('input[aria-label="Label filters"]') as HTMLInputElement;
    for (const f of ['aggregation', 'quantile', 'labels', 'groupBy']) {
      field = f;
      metric.ed.patch({ metric: `http_latency_${f}` });   // another definition: checked again
      await wait(400);
      metric.fixture.detectChanges();
      const ed = metric.ed;
      expect({ aggregation: ed.aggregationError(), quantile: ed.quantileError(), labels: ed.labelsError(), groupBy: ed.groupByError() })
        .toEqual({ aggregation: null, quantile: null, labels: null, groupBy: null, [f]: `Refused: ${f}.` });
      expect([...metric.el.querySelectorAll('.field-msg.bad')].map(text)).toEqual([`Refused: ${f}.`]);
      expect([f, labelInput().getAttribute('aria-invalid')]).toEqual([f, f === 'labels' ? 'true' : null]);
    }
    TestBed.resetTestingModule();

    field = 'measure';
    const trace = setup({}, { from: 'traces', q: '{ status = error }' }, { api: { validateAlert } });
    await wait(400);
    trace.fixture.detectChanges();
    expect([trace.ed.measureError(), trace.ed.filterError(), trace.ed.groupByError()]).toEqual(['Refused: measure.', null, null]);
    expect([...trace.el.querySelectorAll('.field-msg.bad')].map(text)).toEqual(['Refused: measure.']);
  });

  it('writes each statistic of a trace rule of the old kind as the measure that reads the same figure', () => {
    const rows: [TraceMetricKind, AlertMeasureKind][] = [
      ['ErrorRatePct', 'ErrorRate'], ['P50Ms', 'P50'], ['P95Ms', 'P95'], ['P99Ms', 'P99'], ['AvgDurationMs', 'Avg'], ['SpanCount', 'Count'],
    ];
    for (const [traceMetric, kind] of rows) {
      const { ed } = setup({ id: 'r2' }, {}, { rule: { ...LEGACY, traceMetric } });
      ed.rewriteAsTraceQL();
      expect([traceMetric, ed.draft().measureKind, ed.draft().filter]).toEqual([traceMetric, kind, '{ service = "check\\"out" }']);
      TestBed.resetTestingModule();
    }
  });
});
