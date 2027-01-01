import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../../core/services/api.service';
import { AuthService } from '../../../core/services/auth.service';
import { AlertRule, ProposedRule } from '../../../core/models/alert.model';
import { newChannel } from '../rule-draft';
import { RuleEditorComponent } from './rule-editor';

const rule: AlertRule = {
  id: 'd1', name: 'Slow checkout', enabled: true, severity: 'Warning', source: 'Trace', filter: '{ service = "checkout" }',
  measure: { kind: 'P95' }, comparator: 'GreaterThan', threshold: 800, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [],
};
const proposal: ProposedRule = {
  id: 'd1', profile: 'Support assistant', why: 'p95 was over 800 ms twice this week.', savedAt: new Date(Date.now() - 12 * 60_000).toISOString(), rule,
};
const GONE = 'There is no such draft any more: it has been approved or rejected.';

/** The rule editor on a draft of an AI assistant: what the admin sees is what goes into force. */
describe('the rule editor on a draft from AI', () => {
  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  function setup(opts: { admin?: boolean; id?: string; api?: Partial<ApiService> } = {}) {
    const api = {
      getPropertyNames: () => of([]), getMetricCatalog: () => of([]),
      getProposedRules: vi.fn(() => of([proposal])),
      approveProposedRule: vi.fn(() => of(rule)),
      rejectProposedRule: vi.fn(() => of(undefined as void)),
      createAlert: vi.fn(), updateAlert: vi.fn(),
      previewAlert: vi.fn(() => of({ value: 3, threshold: 5, wouldFire: false })),
      validateAlert: () => of({ ok: true as const, query: null }),
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(opts.admin ?? true), can: () => true } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ draftId: opts.id ?? 'd1' }), queryParamMap: convertToParamMap({}) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const go = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(RuleEditorComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const button = (text: string) => [...el.querySelectorAll('button')].find(b => b.textContent!.trim() === text);
    return { fixture, ed: fixture.componentInstance, el, api, go, button };
  }
  const words = (e: Element | null) => (e?.textContent ?? '').replace(/\s+/g, ' ').trim();

  it('shows the rule, who proposes it and why, and reads what it would do', () => {
    const { el, ed, api, button } = setup();
    expect(ed.draft()).toMatchObject({ name: 'Slow checkout', filter: '{ service = "checkout" }', measureKind: 'P95', threshold: 800 });
    expect([...el.querySelectorAll('.from-ai p')].map(words)).toEqual([
      'Proposed over MCP by Support assistant, 12 min ago. Nothing is checked or sent until you approve it.', 'p95 was over 800 ms twice this week.']);
    expect([...el.querySelectorAll('.crumb .pill')].map(words)).toEqual(['Trace', 'draft from AI']);
    expect(api.previewAlert).toHaveBeenCalledTimes(1);
    expect(button('Approve')).toBeTruthy();
    expect(button('Save')).toBeUndefined();
  });

  it('approves the rule as the page shows it, with the channels chosen here', () => {
    const { fixture, ed, el, api, go, button } = setup();
    expect(el.textContent).toContain('The AI cannot choose channels. Without one the rule fires on the Alerts page only.');
    ed.patch({ threshold: 1200, channels: [{ ...newChannel('webhook'), url: 'https://hooks.example.com/a' }] });
    fixture.detectChanges();
    expect(el.textContent).not.toContain('The AI cannot choose channels.');

    button('Approve')!.click();
    expect(api.approveProposedRule).toHaveBeenCalledExactlyOnceWith('d1', expect.objectContaining({
      name: 'Slow checkout', threshold: 1200, channels: [expect.objectContaining({ type: 'webhook', url: 'https://hooks.example.com/a' })],
    }));
    expect(api.createAlert).not.toHaveBeenCalled();
    expect(api.updateAlert).not.toHaveBeenCalled();
    expect(go).toHaveBeenCalledWith(['/signals']);
    expect(ed.mayLeave()).toBe(true);
  });

  it('stays, and says why, when the server does not take the rule', () => {
    const refused = new HttpErrorResponse({ status: 400, error: { error: 'threshold: a number is needed', field: null } });
    const { fixture, el, go, button } = setup({ api: { approveProposedRule: () => throwError(() => refused) } });
    button('Approve')!.click();
    fixture.detectChanges();
    expect(words(el.querySelector('.status-line.bad'))).toBe('threshold: a number is needed');
    expect(button('Approve')!.disabled).toBe(false);
    expect(go).not.toHaveBeenCalled();
  });

  it('rejects the draft when the admin says so, changed or not', () => {
    const { ed, api, go, button } = setup();
    ed.patch({ threshold: 1 });
    const ask = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true);
    button('Reject')!.click();
    expect(api.rejectProposedRule).not.toHaveBeenCalled();
    button('Reject')!.click();
    expect(ask).toHaveBeenLastCalledWith('Reject the draft "Slow checkout"? It will be deleted.');
    expect(api.rejectProposedRule).toHaveBeenCalledWith('d1');
    expect(go).toHaveBeenCalledWith(['/signals']);
    expect(ed.mayLeave()).toBe(true);
  });

  it('says so when the draft has been decided already', () => {
    const { el, button } = setup({ id: 'other' });
    expect(words(el.querySelector('.panel-empty'))).toBe(`${GONE} Back to the rules`);
    expect(button('Reject')).toBeUndefined();
  });

  it('is an admin\'s page: nobody else is sent a draft', () => {
    const { el, api } = setup({ admin: false });
    expect(api.getProposedRules).not.toHaveBeenCalled();
    expect(words(el.querySelector('.panel-empty'))).toContain("The drafts of AI assistants are an admin's to decide.");
  });
});
