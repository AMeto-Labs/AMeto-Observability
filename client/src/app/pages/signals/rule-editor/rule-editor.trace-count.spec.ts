import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { Observable, NEVER, of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { AlertPreviewHistory, AlertPreviewResult, AlertRule, AlertRuleUpsertRequest, AlertSource, AlertValidation } from '../../../core/models/alert.model';
import { msToLocal } from '../../../shared/utils/time-range';
import { TraceFilterFields } from '../../../shared/utils/traceql';
import { newChannel } from '../rule-draft';
import { RuleEditorComponent } from './rule-editor';

const wait = (ms: number) => new Promise(r => setTimeout(r, ms));

/**
 * The search of the design canvas («Алерты», Alerts-count-traces), as the Traces page's Alert button hands it
 * over.
 */
const SEARCH = { from: 'traces', mode: 'filter', svc: 'checkout', name: 'pay', status: 'Error', min: '200' };
const FIELDS: TraceFilterFields = { service: 'checkout', name: 'pay', status: 'Error', minMs: 200, maxMs: null, http: '' };
const ASKED = { service: 'checkout', name: 'pay', status: 'Error', minDurationMs: 200, maxDurationMs: null, httpStatus: null };

/** A stored rule that counts the traces of that search. */
const RULE: AlertRule = {
  id: 'r5', name: 'Slow payments', enabled: true, severity: 'Warning', source: 'Trace',
  comparator: 'GreaterOrEqual', threshold: 10, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [],
  // As the server stores it: the nearest TraceQL beside it, for a release that knows no such rules.
  filter: '{ service = "checkout" && status = error && name =~ ".*pay.*" && duration >= 200ms }', measure: { kind: 'Count', property: null },
  traceSearch: ASKED,
};

/** A rule on the spans of a query. */
const TRACEQL: AlertRule = { ...RULE, name: 'Errors', filter: '{ status = error }', measure: { kind: 'P95', property: null }, groupBy: ['service'], perGroup: true, traceSearch: undefined };

function historyUpTo(at: string): AlertPreviewHistory {
  return {
    range: '1h', stepSeconds: 60, points: [{ at: '2027-01-01T07:00:00Z', value: 3, groups: [] }, { at, value: 12, groups: [] }], groups: [], firings: 1, firingSeconds: 66_600,
    coveredSeconds: 3_600, partial: false, busy: false, median: 3, p95: 12, peak: 12,
  };
}

/**
 * A rule that counts traces: the fields of the Traces page's Filter mode in the editor, what the preview says
 * of their count and where it links, the window for a long minimum duration, and the switch between the fields
 * and TraceQL.
 */
describe('the rule editor, for a rule that counts traces', () => {
  let previews: AlertRuleUpsertRequest[];
  let validated: AlertRuleUpsertRequest[];
  let saved: AlertRuleUpsertRequest[];
  let servicesAsked: string[];

  function setup(query: Record<string, string>, opts: { rule?: AlertRule; api?: Partial<ApiService>; mayView?: boolean } = {}) {
    previews = []; validated = []; saved = []; servicesAsked = [];
    const api: Partial<ApiService> = {
      getPropertyNames: () => of([]),
      getMetricCatalog: () => of([]),
      getAlert: () => of(opts.rule!),
      getLatency: (from: string) => {
        servicesAsked.push(from);
        return of(['web', '', 'checkout', 'billing'].map(service => ({ service })) as any);   // one that gave no name
      },
      previewAlert: (req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> => {
        previews.push(req);
        return of({ value: 12, threshold: req.threshold, wouldFire: 12 >= req.threshold, road: 'traces' });
      },
      validateAlert: (req: AlertRuleUpsertRequest): Observable<AlertValidation> => {
        validated.push(req);
        return of({ ok: true as const, query: null, road: req.traceSearch ? 'traces' : 'spans' });
      },
      updateAlert: (_: string, req: AlertRuleUpsertRequest) => { saved.push(req); return of(opts.rule!); },
      createAlert: (req: AlertRuleUpsertRequest) => { saved.push(req); return of(RULE); },
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(true), can: () => opts.mayView ?? true } },
        { provide: ActivatedRoute, useValue: { snapshot: {
          paramMap: convertToParamMap(opts.rule ? { id: opts.rule.id } : {}), queryParamMap: convertToParamMap(query) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(RuleEditorComponent);
    const el = fixture.nativeElement as HTMLElement;
    const shown = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    return { fixture, ed: fixture.componentInstance, el, shown };
  }

  const text = (e: Element | null | undefined) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
  const sections = (el: HTMLElement) => [...el.querySelectorAll('.ed-left .sct')].map(text);
  const field = (el: HTMLElement, label: string) => [...el.querySelectorAll('.tf label')]
    .find(l => text(l.querySelector('span')) === label)?.querySelector('input, select') as HTMLInputElement | HTMLSelectElement;
  const shownIn = (el: HTMLElement) => ['Operation', 'Service', 'Status', 'Min ms', 'Max ms', 'HTTP'].map(label => field(el, label).value);
  const way = (el: HTMLElement, name: string) => [...el.querySelectorAll<HTMLButtonElement>('.how button')].find(b => text(b) === name)!;
  const primary = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('.hdr-actions .btn-primary')!;
  const link = (el: HTMLElement) => [...el.querySelectorAll<HTMLAnchorElement>('.q-box a')].find(a => text(a) === 'Open in Traces')!;
  function type(input: HTMLInputElement | HTMLSelectElement, value: string, badInput = false): void {
    Object.defineProperty(input, 'validity', { configurable: true, get: () => ({ badInput }) });
    input.value = badInput ? '' : value;   // what a browser says of a number field whose text is no number
    input.dispatchEvent(new Event(input instanceof HTMLSelectElement ? 'change' : 'input'));
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  // ── The fields ────────────────────────────────────────────────────────────

  it('takes the fields of the Traces page\'s search, names the rule by them, and counts their traces at once', async () => {
    const { ed, el, shown } = setup({ ...SEARCH, max: '900.5', http: '5xx' });
    await shown();
    expect(ed.draft()).toMatchObject({
      source: 'Trace', traceSearch: { ...FIELDS, maxMs: 900.5, http: '5xx' }, filter: '', windowSeconds: 300,
      name: 'Traces: “pay”, checkout, Error, 200–900.5 ms, 5xx',
    });
    expect([...el.querySelectorAll('.crumb .pill')].map(text)).toEqual(['Traces', 'from Traces']);
    expect(shownIn(el)).toEqual(['pay', 'checkout', 'Error', '200', '900.5', '5xx']);
    expect([...(field(el, 'Service') as HTMLSelectElement).options].map(text)).toEqual(['All services', 'billing', 'checkout', 'web']);
    expect([way(el, 'Filter'), way(el, 'TraceQL')].map(b => b.getAttribute('aria-checked'))).toEqual(['true', 'false']);

    expect(previews).toHaveLength(1);
    const { filter, measure, groupBy, perGroup, maxGroups, service, traceMetric } = previews[0];
    expect(previews[0]).toMatchObject({ source: 'Trace', traceSearch: { ...ASKED, maxDurationMs: 900.5, httpStatus: '5xx' }, windowSeconds: 300 });
    // Nothing of a rule on spans: the server refuses keys on such a rule, and takes a filter for one of a page
    // that knows none of them.
    expect([filter, measure, groupBy, perGroup, maxGroups, service, traceMetric]).toEqual(Array(7).fill(undefined));
  });

  it('says what it counts, and asks for nothing that a count of traces does not have', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    expect(sections(el)).toEqual(['What to watch', 'Condition', 'Notify']);
    expect(text(el.querySelector('.counts-traces'))).toBe('Counts traces: the ones the Traces page lists for these fields, every one of them.');
    expect(text(el.querySelector('.cond-row span'))).toBe('Alert when the number of traces is');

    ed.setTraceMode('traceql');
    await shown();
    expect(sections(el)).toEqual(['What to watch', 'Value', 'Split by', 'How the value is read', 'Condition', 'Notify']);
    expect(el.querySelector('.counts-traces')).toBeNull();
    expect(text(el.querySelector('.counts-spans'))).toBe('Counts spans: each one that meets every condition itself.');
    expect(text(el.querySelector('.cond-row span'))).toBe('Alert when the value is');
    ed.setMeasure('P95');   // no count
    await shown();
    expect(el.querySelector('.counts-spans')).toBeNull();
  });

  it('asks for what its fields say, and reads it on Enter', async () => {
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter' });
    await shown();
    expect(ed.draft().name).toBe('All traces');
    type(field(el, 'Operation'), 'GET /pay ');
    type(field(el, 'Service'), 'web');
    type(field(el, 'Status'), 'Ok');
    type(field(el, 'Min ms'), '0.5');
    type(field(el, 'Max ms'), '20');
    type(field(el, 'HTTP'), '404');
    await shown();
    expect(ed.draft().traceSearch).toEqual({ service: 'web', name: 'GET /pay ', status: 'Ok', minMs: 0.5, maxMs: 20, http: '404' });
    for (const label of ['Operation', 'Min ms', 'Max ms']) {
      const before = previews.length;
      type(field(el, 'Operation'), `GET /pay ${label}`);
      field(el, label).dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter' }));
      expect([label, previews.length]).toEqual([label, before + 1]);
      expect(previews.at(-1)!.traceSearch).toEqual(
        { service: 'web', name: `GET /pay ${label}`, status: 'Ok', minDurationMs: 0.5, maxDurationMs: 20, httpStatus: '404' });
    }
    // A blank service or name is none, as the list reads them.
    type(field(el, 'Operation'), '  ');
    type(field(el, 'Service'), '');
    ed.runPreview();
    expect(previews.at(-1)!.traceSearch).toMatchObject({ service: null, name: null });
  });

  it('checks its fields again when one changes, and says that the value is of what they were', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    await wait(400);
    expect([ed.previewStale(), validated.length]).toEqual([false, 1]);
    type(field(el, 'Operation'), 'refund');
    expect(ed.previewStale()).toBe(true);
    await shown();
    await wait(400);
    expect(validated.map(r => r.traceSearch!.name)).toEqual(['pay', 'refund']);
    ed.runPreview();
    expect(ed.previewStale()).toBe(false);
  });

  it('calls the rule what its fields say while nobody has called it otherwise', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    type(field(el, 'Service'), 'web');
    type(field(el, 'Min ms'), '');
    expect(ed.draft().name).toBe('Traces: “pay”, web, Error');
    ed.patch({ name: 'Payments' });
    type(field(el, 'Operation'), 'refund');
    expect(ed.draft().name).toBe('Payments');
  });

  it('shows a status, a code and a service that its menus do not offer as they are', async () => {
    const { el, shown } = setup({ from: 'traces', mode: 'filter', svc: 'gone', status: 'unset', http: '418' });
    await shown();
    expect(shownIn(el)).toEqual(['', 'gone', 'Unset', '', '', '418']);
    expect([...(field(el, 'Service') as HTMLSelectElement).options].map(text)).toEqual(['All services', 'billing', 'checkout', 'web', 'gone']);
    expect([...(field(el, 'Status') as HTMLSelectElement).options].map(text)).toEqual(['All statuses', 'OK', 'Error', 'Unset']);
  });

  it('asks for the services once, and only for a rule that has their menu', async () => {
    const log = setup({});
    await log.shown();
    expect(servicesAsked).toEqual([]);
    log.ed.setSource('Trace');
    await log.shown();
    log.ed.setSource('Log');
    await log.shown();
    log.ed.setSource('Trace');
    await log.shown();
    expect(servicesAsked).toHaveLength(1);
    expect(Math.round((Date.now() - Date.parse(servicesAsked[0])) / 86_400_000)).toBe(30);
    expect([...(field(log.el, 'Service') as HTMLSelectElement).options].map(text)).toEqual(['All services', 'billing', 'checkout', 'web']);
    TestBed.resetTestingModule();

    // Neither a refusal nor a viewer who may not see traces takes the rule's own service away.
    for (const opts of [{ api: { getLatency: () => throwError(() => new HttpErrorResponse({ status: 503 })) } }, { mayView: false }]) {
      const { el, shown } = setup(SEARCH, opts);
      await shown();
      expect([...(field(el, 'Service') as HTMLSelectElement).options].map(text)).toEqual(['All services', 'checkout']);
      expect(servicesAsked).toEqual([]);
      TestBed.resetTestingModule();
    }
  });

  it('sends nothing while a bound is no number, and says which', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    await wait(400);
    const asked = [previews.length, validated.length];
    const words = () => [...el.querySelectorAll('.field-msg.bad')].map(text);
    const test = [...el.querySelectorAll<HTMLButtonElement>('.hdr-actions .btn-secondary')].find(b => text(b) === 'Send test')!;
    ed.patch({ channels: [newChannel('webhook')] });
    for (const label of ['Min ms', 'Max ms']) {
      type(field(el, label), '5e', true);
      await shown();
      expect(words()).toEqual([`${label} is not a number: write it as 250, 0.5 or 1e-3`]);
      expect([field(el, label).getAttribute('aria-invalid'), primary(el).disabled, test.disabled]).toEqual(['true', true, true]);
      ed.runPreview();
      ed.save();
      await wait(400);
      expect([previews.length, validated.length, saved.length]).toEqual([...asked, 0]);
      type(field(el, label), '5e2');
      await shown();
      expect([words(), field(el, label).getAttribute('aria-invalid'), primary(el).disabled, test.disabled]).toEqual([[], null, false, false]);
      await wait(400);
      asked[1]++;   // checked again, with the bound
      expect(validated).toHaveLength(asked[1]);
    }
    expect(validated.at(-1)!.traceSearch).toMatchObject({ minDurationMs: 500, maxDurationMs: 500 });

    // Two of them, mended one after the other.
    for (const label of ['Min ms', 'Max ms']) type(field(el, label), '5e', true);
    expect(ed.unreadBound()).toBe('Min ms');
    type(field(el, 'Min ms'), '5');
    expect(ed.unreadBound()).toBe('Max ms');
  });

  it('forgets a bound that was no number with the field that held it', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    type(field(el, 'Min ms'), '5e', true);
    ed.setTraceMode('traceql');
    await shown();
    expect([ed.unreadBound(), primary(el).disabled]).toEqual([null, false]);
    ed.setTraceMode('filter');
    await shown();
    expect([ed.unreadBound(), field(el, 'Min ms').value, primary(el).disabled]).toEqual([null, '', false]);
    type(field(el, 'Max ms'), '5e', true);
    ed.setSource('Log');
    ed.patch({ filter: "@l = 'Error'" });
    await shown();
    expect([ed.unreadBound(), primary(el).disabled]).toEqual([null, false]);
  });

  it('shows the server\'s refusal of the fields under them', async () => {
    const REFUSED = 'The minimum duration is above the maximum.';
    const { el, shown } = setup({ ...SEARCH, max: '100' }, { api: {
      previewAlert: () => NEVER,
      validateAlert: () => throwError(() => new HttpErrorResponse({ status: 400, error: { error: REFUSED, field: 'traceSearch' } })),
    } });
    await shown();
    await wait(400);
    await shown();
    expect([...el.querySelectorAll('.ed-left .field-msg.bad')].map(text)).toEqual([REFUSED]);
  });

  // ── What the preview says of the count ────────────────────────────────────

  it('says how many traces there are now, and links to them on the Traces page', async () => {
    const at = '2027-01-01T08:00:00.500Z';
    let value = 12;
    const { ed, el, shown } = setup({ ...SEARCH, http: '5xx' }, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => {
        previews.push(req);
        return of({ value, threshold: req.threshold, wouldFire: value >= req.threshold, road: 'traces' as const, history: historyUpTo(at) });
      },
    } });
    ed.patch({ threshold: 10 });
    ed.runPreview();
    await shown();
    expect(text(el.querySelector('.pv-now'))).toBe('Now: 12 traces ≥ 10 → would fire');
    expect([...el.querySelectorAll('.legend .lg')].map(text)).toEqual(['traces', 'threshold 10', 'past it']);
    expect([...el.querySelectorAll('.tile b')].map(text)).toEqual(['1 time', '18 h 30 min', 'yes']);
    expect([...el.querySelectorAll('.q-box')].map(box => [...box.children].map(text))).toEqual([
      ['The same search on the Traces page Open in Traces', '“pay” · checkout · Error · ≥ 200 ms · 5xx', '12 traces in the last 5 min.'],
    ]);

    // The five minutes that were read, by the server's clock, to whole seconds that leave none of them out.
    const address = () => Object.fromEntries(new URL(link(el).href, 'http://x').searchParams);
    const end = Date.parse('2027-01-01T08:00:00Z');
    expect(new URL(link(el).href, 'http://x').pathname).toBe('/traces');
    const there = {
      svc: 'checkout', name: 'pay', status: 'Error', min: '200', http: '5xx', range: 'custom', cfrom: msToLocal(end - 300_000), cto: msToLocal(end + 1_000),
    };
    expect(address()).toEqual(there);

    // Of what was read, whatever the fields say by now.
    type(field(el, 'Operation'), 'refund');
    ed.patch({ windowSeconds: 600 });
    await shown();
    expect(address()).toEqual(there);
    expect(text(el.querySelector('.q-box .q'))).toBe('“pay” · checkout · Error · ≥ 200 ms · 5xx');
    expect(text(el.querySelector('.q-box .hint'))).toBe('12 traces in the last 5 min.');

    value = 1;
    ed.runPreview();
    await shown();
    expect(text(el.querySelector('.pv-now'))).toBe('Now: 1 trace < 10 → ok');
    expect(text(el.querySelector('.q-box .hint'))).toBe('1 trace in the last 10 min.');
    expect(address()).toEqual({ ...there, name: 'refund', cfrom: msToLocal(end - 600_000) });
  });

  it('links to every trace of the window where the rule has no field, and by its own clock where the server gave no history', async () => {
    const before = Date.now();
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter' });
    await shown();
    expect(text(el.querySelector('.q-box .q'))).toBe('all traces');
    const { range, cfrom, cto, ...fields } = ed.tracesCounted()!.params;
    expect([range, fields]).toEqual(['custom', { svc: null, name: null, status: null, http: null, min: null, max: null }]);
    expect(Date.parse(cto)).toBeGreaterThanOrEqual(before);
    expect(Date.parse(cto)).toBeLessThanOrEqual(Date.now() + 1_000);
    expect(Math.abs(Date.parse(cto) - Date.parse(cfrom) - 300_500)).toBeLessThanOrEqual(500);
  });

  it('says that a count is a floor where not all of the window could be read', async () => {
    let answer: Partial<AlertPreviewResult> = { value: 12, atLeast: 12, wouldFire: true };
    const { ed, el, shown } = setup(SEARCH, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => {
        previews.push(req);
        return of({ value: null, threshold: req.threshold, wouldFire: false, partial: true, road: 'traces' as const,
          partialReason: 'part of the window\'s trace data could not be read', ...answer });
      },
    } });
    ed.patch({ threshold: 10 });
    const says = async () => { ed.runPreview(); await shown(); return [el.querySelector('.pv-now'), el.querySelector('.traces-floor'), el.querySelector('.q-box .hint')].map(text); };
    const FLOOR = 'Some traces of this window could not be read, so the count is a floor.';
    expect(await says()).toEqual(['Now: at least 12 traces ≥ 10 → would fire',
      `${FLOOR} Past the threshold it fires; short of it, a check keeps the rule's state.`, 'At least 12 traces in the last 5 min.']);
    // The general words for a window read in part are of events and spans.
    expect([...el.querySelectorAll('.pv .field-msg.warn')].map(text)).toHaveLength(1);

    answer = { atLeast: 4 };
    expect(await says()).toEqual(['Now: at least 4 traces ≥ 10 → no verdict',
      `${FLOOR} Past the threshold it fires; short of it, a check keeps the rule's state.`, 'At least 4 traces in the last 5 min.']);

    ed.patch({ comparator: 'LessThan' });
    expect(await says()).toEqual(['Now: at least 4 traces < 10 → no verdict',
      `${FLOOR} Above the threshold it does not fire; below it, a check keeps the rule's state.`, 'At least 4 traces in the last 5 min.']);
  });

  // ── The window ────────────────────────────────────────────────────────────

  // A trace is counted by the start of its root span, which arrives once it has ended (AlertTraceRuleTests).
  // Twice the minimum, up to a whole minute.
  const WHY = (shown: string) =>
    `Twice the minimum duration, ${shown}: a trace counts only once its root span has ended, and one longer than the window never does.`;

  it('takes a longer window for a long minimum duration, says why, and gives the window back', async () => {
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter', min: '600000' });
    await shown();
    const state = async () => { await shown(); return [ed.draft().windowSeconds, text(el.querySelector('.window-note'))]; };
    expect(text(el.querySelector<HTMLSelectElement>('select[aria-label="Window"]')!.selectedOptions[0])).toBe('20 min');
    expect(previews[0].windowSeconds).toBe(1200);
    expect(await state()).toEqual([1200, WHY('10 min')]);

    type(field(el, 'Min ms'), '200000');
    expect(await state()).toEqual([420, WHY('200 s')]);
    type(field(el, 'Min ms'), '150001.5');
    expect(await state()).toEqual([360, WHY('150001.5 ms')]);
    type(field(el, 'Min ms'), '150000');   // a new rule's five minutes hold it twice
    expect(await state()).toEqual([300, '']);
    type(field(el, 'Max ms'), '600000');   // a maximum needs no window
    expect(await state()).toEqual([300, '']);
  });

  it('leaves a window that somebody chose, and one that is long enough', async () => {
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter', min: '600000' });
    await shown();
    ed.patch({ windowSeconds: 1800 });
    await shown();
    expect(el.querySelector('.window-note')).toBeNull();
    type(field(el, 'Min ms'), '700000');   // twice that is 24 min
    expect(ed.draft().windowSeconds).toBe(1800);
    type(field(el, 'Min ms'), '1000000');
    expect(ed.draft().windowSeconds).toBe(2040);
    type(field(el, 'Min ms'), '');
    expect(ed.draft().windowSeconds).toBe(1800);
    type(field(el, 'Min ms'), '1000000');
    ed.patch({ windowSeconds: 60 });       // somebody's own, however short, as long as the minimum is not changed
    type(field(el, 'Operation'), 'pay');
    expect(ed.draft().windowSeconds).toBe(60);
  });

  it('says of a window that somebody chose why no such trace can be in it', async () => {
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter', min: '120000' });
    await shown();
    const note = async (windowSeconds: number) => { ed.patch({ windowSeconds }); await shown(); return text(el.querySelector('.window-note')); };
    const short = WHY('2 min').replace('Twice', 'No longer than');
    expect([await note(60), await note(120), await note(121), await note(300)]).toEqual([short, short, '', '']);
  });

  it('keeps a window longer only for a rule that has the long minimum', async () => {
    const { ed } = setup({ from: 'traces', mode: 'filter', min: '600000' });
    const windowIn = (source: AlertSource) => { ed.setSource(source); return ed.draft().windowSeconds; };
    expect([ed.draft().windowSeconds, windowIn('Log'), windowIn('Metric'), windowIn('Trace')]).toEqual([1200, 300, 300, 1200]);
    // One that somebody chose goes with the rule.
    ed.patch({ windowSeconds: 1800 });
    expect([windowIn('Log'), windowIn('Trace')]).toEqual([1800, 1800]);
    ed.patch({ windowSeconds: 600 });
    expect([windowIn('Log'), windowIn('Trace')]).toEqual([600, 1200]);
  });

  // ── The fields and TraceQL ────────────────────────────────────────────────

  it('goes on in TraceQL from the fields, and back to them', async () => {
    const { ed, el, shown } = setup(SEARCH);
    await shown();
    way(el, 'TraceQL').click();
    await shown();
    const NEAR = '{ service = "checkout" && status = error && name =~ ".*pay.*" && duration >= 200ms }';
    expect(ed.draft()).toMatchObject({ traceSearch: null, filter: NEAR, measureKind: 'Count', groupBy: [], perGroup: true });
    expect((el.querySelector('input[aria-label="TraceQL filter"]') as HTMLInputElement).value).toBe(NEAR);
    // The count on screen was of traces: it says nothing of this rule.
    expect([ed.preview(), el.querySelector('.pv-now')]).toEqual([null, null]);
    ed.runPreview();
    expect(previews.at(-1)).toMatchObject({ traceSearch: null, filter: NEAR, measure: { kind: 'Count', property: null } });

    way(el, 'Filter').click();
    await shown();
    expect(ed.draft()).toMatchObject({ traceSearch: FIELDS, filter: '' });
    expect(shownIn(el)).toEqual(['pay', 'checkout', 'Error', '200', '', '']);

    // Nobody has written any TraceQL: it starts from what the fields are by now.
    type(field(el, 'Operation'), 'refund');
    way(el, 'TraceQL').click();
    expect(ed.draft().filter).toBe(NEAR.replace('pay', 'refund'));
  });

  it('keeps the TraceQL that somebody wrote while the fields are tried', async () => {
    const own = { filter: '{ status = error }', measureKind: 'P95', groupBy: ['service'], perGroup: true };
    const { ed, el, shown } = setup({}, { rule: TRACEQL });
    await shown();
    way(el, 'Filter').click();
    await shown();
    expect(shownIn(el)).toEqual(['', '', '', '', '', '']);
    type(field(el, 'Operation'), 'pay');
    ed.runPreview();
    expect(previews.at(-1)).toMatchObject({ traceSearch: { name: 'pay' } });
    way(el, 'TraceQL').click();
    expect(ed.draft()).toMatchObject({ ...own, traceSearch: null, name: 'Errors' });
    ed.patch({ perGroup: false });
    way(el, 'Filter').click();
    expect(ed.draft().traceSearch).toMatchObject({ name: 'pay' });
    way(el, 'TraceQL').click();
    expect(ed.draft()).toMatchObject({ ...own, perGroup: false });
    way(el, 'TraceQL').click();   // where it is already
    expect(ed.draft()).toMatchObject({ ...own, perGroup: false });
  });

  it('takes TraceQL with a measure or keys of its own for somebody\'s, though its filter is the one it was given', async () => {
    for (const change of [{ measureKind: 'ErrorRate' as const }, { groupBy: ['name'] }]) {
      const { ed } = setup(SEARCH);
      ed.setTraceMode('traceql');
      const { filter } = ed.draft();
      ed.patch(change);
      ed.setTraceMode('filter');
      ed.setSearch({ name: 'refund' });
      ed.setTraceMode('traceql');
      expect(ed.draft()).toMatchObject({ filter, ...change });
      TestBed.resetTestingModule();
    }
  });

  it('calls the rule what it watches after a switch, unless somebody has called it otherwise', () => {
    const { ed } = setup(SEARCH);
    ed.setTraceMode('traceql');
    expect(ed.draft().name).toBe('{ service = "checkout" && status = error && nam…');
    ed.setTraceMode('filter');
    expect(ed.draft().name).toBe('Traces: “pay”, checkout, Error, ≥ 200 ms');
    ed.patch({ name: 'Payments' });
    ed.setTraceMode('traceql');
    ed.setTraceMode('filter');
    expect(ed.draft().name).toBe('Payments');
  });

  it('starts a new rule on traces in the fields, and gives back what it watched on return to the source', () => {
    const { ed } = setup({});
    ed.setSource('Trace');
    expect(ed.draft()).toMatchObject({ source: 'Trace', name: '', traceSearch: { service: '', name: '', status: '', minMs: null, maxMs: null, http: '' } });
    ed.setSearch({ name: 'pay' });
    ed.setSource('Log');
    expect([ed.draft().traceSearch, ed.isTraceCount()]).toEqual([null, false]);
    ed.runPreview();
    expect(previews.at(-1)!.traceSearch).toBeNull();
    ed.setSource('Metric');
    expect(ed.draft().traceSearch).toBeNull();
    ed.setSource('Trace');
    expect(ed.draft().traceSearch).toMatchObject({ name: 'pay' });
  });

  it('takes an address with a query for TraceQL, in whatever mode it says it was', async () => {
    // As the release before wrote the same search.
    const q = '{ nestedSetParent < 0 && name =~ ".*pay.*" && duration >= 600000ms }';
    const { ed, el, shown } = setup({ from: 'traces', mode: 'filter', q, counts: 'traces', name: 'Traces: “pay”, ≥ 600000 ms', min: '600000' });
    await shown();
    expect(ed.draft()).toMatchObject({ traceSearch: null, filter: q, measureKind: 'Count', windowSeconds: 300 });
    expect(el.querySelector('.tf')).toBeNull();
    TestBed.resetTestingModule();

    const nothing = setup({ from: 'traces' });   // the page was in TraceQL, with nothing in its field
    expect(nothing.ed.draft()).toMatchObject({ traceSearch: null, filter: '', name: 'all spans' });
  });

  // ── A stored rule ─────────────────────────────────────────────────────────

  it('opens a stored rule by its fields, leaves it in peace, and saves them', async () => {
    const { ed, el, shown } = setup({}, { rule: RULE });
    await shown();
    expect(ed.draft()).toMatchObject({ name: 'Slow payments', legacyTrace: false, traceSearch: FIELDS, filter: '' });
    expect([shownIn(el), ed.mayLeave()]).toEqual([['pay', 'checkout', 'Error', '200', '', ''], true]);
    expect(previews[0].traceSearch).toEqual(ASKED);

    type(field(el, 'Min ms'), '600000');
    expect(ed.draft()).toMatchObject({ name: 'Slow payments', windowSeconds: 1200 });
    ed.save();
    expect(saved).toHaveLength(1);
    expect(saved[0]).toMatchObject({ source: 'Trace', traceSearch: { ...ASKED, minDurationMs: 600_000 }, windowSeconds: 1200 });
    expect([saved[0].filter, saved[0].measure]).toEqual([undefined, undefined]);
  });

  it('asks before it is left once a field has changed', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const { ed, el, shown } = setup({}, { rule: RULE });
    await shown();
    type(field(el, 'HTTP'), '5xx');
    expect(ed.mayLeave()).toBe(false);
    expect(confirm).toHaveBeenCalledTimes(1);
  });
});
