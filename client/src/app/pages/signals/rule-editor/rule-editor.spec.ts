import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { Observable, Subject, of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { AlertDraft, AlertPreviewResult, AlertRule, AlertRuleUpsertRequest } from '../../../core/models/alert.model';
import { RuleEditorComponent } from './rule-editor';

const BROKEN = '@l = )';
const PARSER_SAYS = "Unexpected ')' at position 5";

const stored: AlertRule = {
  id: 'r1', name: 'Payment errors', enabled: true, severity: 'Critical', source: 'Log',
  comparator: 'GreaterOrEqual', threshold: 5, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  filter: "@l = 'Error'", noData: false, traceMetric: 'ErrorRatePct',
  channels: [{ type: 'webhook', ref: 0, url: 'https://hooks.example/x', headers: { Authorization: '********' } } as AlertRule['channels'][number]],
};

type Validated = { ok: true; query?: string | null };

const wait = (ms: number) => new Promise(r => setTimeout(r, ms));

/**
 * The rule editor page against a stubbed API: what the Logs page's Alert button hands it, the
 * parser's word under a filter it refuses, one preview in flight, a save that sends the rule back
 * whole, and what it does not ask for someone who is not an admin.
 */
describe('the rule editor', () => {
  let previews: AlertRuleUpsertRequest[];
  let validated: AlertRuleUpsertRequest[];
  let drafts: string[];
  let updates: [string, AlertRuleUpsertRequest][];

  const result: AlertPreviewResult = { value: 3, threshold: 5, wouldFire: false, query: "@l = 'Error'" };

  function setup(params: Record<string, string>, query: Record<string, string>,
                 opts: { admin?: boolean; viewsLogs?: boolean; api?: Partial<ApiService> } = {}) {
    previews = []; validated = []; drafts = []; updates = [];
    const admin = opts.admin ?? true;
    const api: Partial<ApiService> = {
      getPropertyNames: () => of(['Elapsed', 'RequestPath']),
      getMetricCatalog: () => of([]),
      getAlert: (id: string) => id === 'r1' ? of(stored) : throwError(() => new HttpErrorResponse({ status: 404 })),
      draftAlert: (q: string): Observable<AlertDraft> => {
        drafts.push(q);
        return of({ filter: "@service = 'checkout'", measures: [{ kind: 'Avg', property: 'Elapsed', column: 'avg(Elapsed)' }], groupBy: ['RequestPath'] });
      },
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); return of(result); },
      validateAlert: (req: AlertRuleUpsertRequest) => {
        validated.push(req);
        return req.filter === BROKEN
          ? throwError(() => new HttpErrorResponse({ status: 400, error: { error: PARSER_SAYS, field: 'filter' } }))
          : of({ ok: true as const, query: req.filter ?? null });
      },
      updateAlert: (id: string, req: AlertRuleUpsertRequest) => { updates.push([id, req]); return of(stored); },
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(admin), can: () => opts.viewsLogs ?? admin } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap(params), queryParamMap: convertToParamMap(query) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(RuleEditorComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const area = () => el.querySelector('app-filter-field textarea') as HTMLTextAreaElement;
    return { fixture, ed: fixture.componentInstance, el, area };
  }

  function type(area: HTMLTextAreaElement, text: string): void {
    area.value = text;
    area.dispatchEvent(new Event('input'));
  }

  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  it('takes what the Logs page showed apart on the server, and reads the rule\'s value at once', () => {
    const q = "select avg(Elapsed) where @service = 'checkout' group by RequestPath";
    const { fixture, ed, area } = setup({}, { from: 'logs', q });
    fixture.detectChanges();

    expect(drafts).toEqual([q]);
    const d = ed.draft();
    expect([d.filter, d.measureKind, d.measureProperty, d.groupBy, d.perGroup]).toEqual(
      ["@service = 'checkout'", 'Avg', 'Elapsed', ['RequestPath'], true]);
    expect(d.name).toBe("avg(Elapsed) of @service = 'checkout' by RequestPath");
    expect(area().value).toBe("@service = 'checkout'");

    expect(previews.length).toBe(1);
    expect(previews[0]).toMatchObject({
      filter: "@service = 'checkout'", measure: { kind: 'Avg', property: 'Elapsed' },
      groupBy: ['RequestPath'], perGroup: true, range: '24h', channels: [],
    });
  });

  it('shows the parser\'s message under a filter it refuses, and marks the field', async () => {
    const { fixture, el, area } = setup({}, {});
    type(area(), BROKEN);
    fixture.detectChanges();
    expect(el.querySelector('.field-msg')?.textContent).toContain('Checking');

    await wait(400);   // the validation waits for typing to stop
    fixture.detectChanges();

    expect(validated.map(v => v.filter)).toEqual([BROKEN]);
    expect(validated[0].channels).toEqual([]);   // the definition only: no channel, no secret
    expect(el.querySelector('.field-msg.bad')?.textContent).toContain(PARSER_SAYS);
    expect(area().getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('.filter-frame.bad')).not.toBeNull();
  });

  it('drops the check of the text before the moment the text changes, not when typing stops', async () => {
    const checks: Subject<Validated>[] = [];
    const { fixture, ed, area } = setup({}, {}, { api: {
      validateAlert: (req: AlertRuleUpsertRequest) => { validated.push(req); const s = new Subject<Validated>(); checks.push(s); return s; },
    } });
    type(area(), "@l = 'Error'");
    fixture.detectChanges();
    await wait(350);   // past the pause: the check of this text is on its way
    expect(checks.length).toBe(1);

    type(area(), "@l = 'Error' and RequestPath = '/pay'");
    fixture.detectChanges();
    expect(checks[0].observed).toBe(false);      // its request is cancelled at once
    expect(ed.check().state).toBe('checking');   // and no "Valid" stands under the new text
    expect(ed.logsQuery()).toBeNull();           // nor the query of the old one behind "Open in Logs"
  });

  it('keeps one preview in flight: a new read cancels the one before, and leaving the page the last', () => {
    const answers: Subject<AlertPreviewResult>[] = [];
    const { fixture, ed } = setup({ id: 'r1' }, {}, { api: {
      previewAlert: (req: AlertRuleUpsertRequest) => { previews.push(req); const s = new Subject<AlertPreviewResult>(); answers.push(s); return s; },
    } });
    expect(answers.length).toBe(1);   // the read on opening

    ed.runPreview('7d');
    expect(answers[0].observed).toBe(false);
    ed.runPreview('1h');
    ed.runPreview('1h');              // the same read again — an Enter held down — is not asked twice
    expect(answers.length).toBe(3);
    expect(answers[1].observed).toBe(false);

    answers[1].next({ ...result, value: 7 });   // the 7d read answers late: it was cancelled, nothing changes
    expect(ed.preview()).toBeNull();
    answers[2].next({ ...result, value: 9 });
    answers[2].complete();
    expect([ed.preview()?.value, ed.range(), ed.previewing()]).toEqual([9, '1h', false]);

    ed.runPreview('24h');
    expect(answers[3].observed).toBe(true);
    fixture.destroy();
    expect(answers[3].observed).toBe(false);    // leaving the page cancels it, and the slot it holds
  });

  it('says the verdict the preview was read with, not the draft\'s condition changed since', () => {
    const { fixture, ed, el } = setup({ id: 'r1' }, {});
    const now = () => el.querySelector('.pv-now')?.textContent?.replace(/\s+/g, ' ') ?? '';
    ed.patch({ comparator: 'GreaterThan' });
    fixture.detectChanges();
    expect(ed.previewComparator()).toBe('GreaterOrEqual');
    // Read with "≥ 5", 3 does not fire: the line says what holds — not "3 ≥ 5", nor the draft's "3 ≤ 5".
    expect(now()).toContain('value 3 < 5 → ok');

    ed.preview.set({ ...result, value: 9, wouldFire: true });
    fixture.detectChanges();
    expect(now()).toContain('value 9 ≥ 5 → WOULD FIRE');
  });

  it('saves a stored rule whole: a webhook keeps the header the form does not show, and its place', () => {
    const { fixture, el } = setup({ id: 'r1' }, {});
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    fixture.detectChanges();

    const save = [...el.querySelectorAll<HTMLButtonElement>('.hdr-actions button')].find(b => b.textContent?.trim() === 'Save')!;
    save.click();

    expect(updates.length).toBe(1);
    const [id, req] = updates[0];
    expect(id).toBe('r1');
    expect(req.filter).toBe("@l = 'Error'");
    expect(req.measure).toBeUndefined();
    expect(req.channels![0]).toMatchObject({ ref: 0, headers: { Authorization: '********' } });
    expect(navigate).toHaveBeenCalledWith(['/signals']);
  });

  it('shows the secret of a stored channel that cannot be read, sends the rule back with it hidden, and says whom a test did not reach', async () => {
    const channels = [
      { ...stored.channels[0], unreadableSecrets: ['Authorization'] },
      { type: 'slack', ref: 1, webhookUrl: '********' },
    ] as AlertRule['channels'];
    const tested: AlertRuleUpsertRequest[] = [];
    const { fixture, ed, el } = setup({ id: 'r1' }, {}, { api: {
      getAlert: () => of({ ...stored, channels }),
      testAlert: (req: AlertRuleUpsertRequest) => { tested.push(req); return of({ sent: 1, unreadable: 1 }); },
    } });
    await fixture.whenStable();
    expect([...el.querySelectorAll('.ch-unreadable')].map(e => e.textContent)).toEqual([expect.stringContaining('the header Authorization cannot be read')]);

    ed.sendTest();
    expect(ed.testStatus()).toBe('Test sent to 1 channel(s) — check they arrived. Nothing was sent to 1: a secret cannot be read');
    expect(tested[0].channels![0]).toMatchObject({ ref: 0, headers: { Authorization: '********' } });
    expect(tested[0].channels![0]).not.toHaveProperty('unreadableSecrets');
  });

  it('asks before leaving a rule with changes not saved, and not after a save', () => {
    const { ed } = setup({ id: 'r1' }, {});
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    expect(ed.mayLeave()).toBe(true);    // nothing changed: nothing to ask
    ed.patch({ name: 'Payment errors, renamed' });
    expect(ed.mayLeave()).toBe(false);
    expect(confirm).toHaveBeenCalledTimes(1);

    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    ed.save();
    expect(ed.mayLeave()).toBe(true);
    expect(confirm).toHaveBeenCalledTimes(1);
  });

  it('turns the measure back to a count with the dead-man\'s switch, and drops split keys when the source changes', () => {
    const { ed } = setup({}, {});
    ed.patch({ measureKind: 'Avg', measureProperty: 'Elapsed', groupBy: ['RequestPath'] });
    ed.setNoData(true);
    expect([ed.draft().measureKind, ed.draft().measureProperty]).toEqual(['Count', '']);

    ed.setSource('Metric');
    expect(ed.draft().groupBy).toEqual([]);
  });

  it('shows a stored rule to someone who is not an admin without the calls the server keeps to admins', async () => {
    const { fixture, el, area } = setup({ id: 'r1' }, {}, { admin: false });
    await wait(400);   // past the validation's wait
    fixture.detectChanges();

    expect(area().value).toBe("@l = 'Error'");
    expect(previews).toEqual([]);
    expect(validated).toEqual([]);
    expect(el.querySelector('.preview-admin')?.textContent).toContain('admins only');
    const save = [...el.querySelectorAll<HTMLButtonElement>('.hdr-actions button')].find(b => b.textContent?.trim() === 'Save')!;
    expect(save.disabled).toBe(true);
  });

  it('makes no draft for someone who is not an admin, and asks property names only of someone who may view logs', () => {
    const props = vi.fn(() => of(['Elapsed']));
    const { el } = setup({}, { from: 'logs', q: 'select count(*) group by @service' },
      { admin: false, viewsLogs: false, api: { getPropertyNames: props } });
    expect(drafts).toEqual([]);
    expect(props).not.toHaveBeenCalled();
    expect(el.textContent).toContain('Rules are created by an admin.');
  });

  it('takes a refused query for the filter only when the parser refused it', () => {
    const refused = (status: number, body?: object) => () => throwError(() => new HttpErrorResponse({ status, error: body }));

    const parser = setup({}, { from: 'logs', q: '@l = (' }, { api: { draftAlert: refused(400, { error: 'bad', field: 'query' }) } });
    expect(parser.ed.draft().filter).toBe('@l = (');
    expect(parser.ed.draftError()).toBeNull();
    TestBed.resetTestingModule();

    const q = 'select count(*) group by @service';
    const down = setup({}, { from: 'logs', q }, { api: { draftAlert: refused(503) } });
    expect(down.ed.draft().filter).toBe('');
    expect(down.ed.draftError()).toContain(q);
  });
});
