import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { Observable, of, throwError } from 'rxjs';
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
  channels: [{ type: 'webhook', url: 'https://hooks.example/x', headers: { Authorization: '********' } } as AlertRule['channels'][number]],
};

/**
 * The rule editor page against a stubbed API: what the Logs page's Alert button hands it, the
 * parser's word under a filter it refuses, and a save that sends the rule back whole.
 */
describe('the rule editor', () => {
  let previews: AlertRuleUpsertRequest[];
  let validated: AlertRuleUpsertRequest[];
  let drafts: string[];
  let updates: [string, AlertRuleUpsertRequest][];

  const result: AlertPreviewResult = { value: 3, threshold: 5, wouldFire: false, query: "@l = 'Error'" };

  function setup(params: Record<string, string>, query: Record<string, string>, admin = true) {
    previews = []; validated = []; drafts = []; updates = [];
    const api: Partial<ApiService> = {
      getPropertyNames: () => of(['Elapsed', 'RequestPath']),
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
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(admin) } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap(params), queryParamMap: convertToParamMap(query) } } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(RuleEditorComponent);
    fixture.detectChanges();
    return { fixture, ed: fixture.componentInstance, el: fixture.nativeElement as HTMLElement };
  }

  afterEach(() => TestBed.resetTestingModule());

  it('takes what the Logs page showed apart on the server, and reads the rule\'s value at once', () => {
    const q = "select avg(Elapsed) where @service = 'checkout' group by RequestPath";
    const { fixture, ed, el } = setup({}, { from: 'logs', q });
    fixture.detectChanges();

    expect(drafts).toEqual([q]);
    const d = ed.draft();
    expect([d.filter, d.measureKind, d.measureProperty, d.groupBy, d.perGroup]).toEqual(
      ["@service = 'checkout'", 'Avg', 'Elapsed', ['RequestPath'], true]);
    expect(d.name).toBe("avg(Elapsed) of @service = 'checkout' by RequestPath");
    expect((el.querySelector('app-filter-field textarea') as HTMLTextAreaElement).value).toBe("@service = 'checkout'");

    expect(previews.length).toBe(1);
    expect(previews[0]).toMatchObject({
      filter: "@service = 'checkout'", measure: { kind: 'Avg', property: 'Elapsed' },
      groupBy: ['RequestPath'], perGroup: true, range: '24h',
    });
  });

  it('shows the parser\'s message under a filter it refuses, and marks the field', async () => {
    const { fixture, el } = setup({}, {});
    const area = el.querySelector('app-filter-field textarea') as HTMLTextAreaElement;
    area.value = BROKEN;
    area.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(el.querySelector('.field-msg')?.textContent).toContain('Checking');

    await new Promise(r => setTimeout(r, 400));   // the validation waits for typing to stop
    fixture.detectChanges();

    expect(validated.map(v => v.filter)).toEqual([BROKEN]);
    expect(el.querySelector('.field-msg.bad')?.textContent).toContain(PARSER_SAYS);
    expect(area.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('.filter-frame.bad')).not.toBeNull();
  });

  it('saves a stored rule whole: a webhook keeps the header the form does not show', () => {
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
    expect((req.channels![0] as unknown as { headers: Record<string, string> }).headers).toEqual({ Authorization: '********' });
    expect(navigate).toHaveBeenCalledWith(['/signals']);
  });

  it('shows a stored rule to someone who is not an admin without the calls the server keeps to admins', async () => {
    const { fixture, el } = setup({ id: 'r1' }, {}, false);
    await new Promise(r => setTimeout(r, 400));   // past the validation's wait
    fixture.detectChanges();

    expect((el.querySelector('app-filter-field textarea') as HTMLTextAreaElement).value).toBe("@l = 'Error'");
    expect(previews).toEqual([]);
    expect(validated).toEqual([]);
    expect(el.querySelector('.preview-admin')?.textContent).toContain('admins only');
    const save = [...el.querySelectorAll<HTMLButtonElement>('.hdr-actions button')].find(b => b.textContent?.trim() === 'Save')!;
    expect(save.disabled).toBe(true);
  });
});
