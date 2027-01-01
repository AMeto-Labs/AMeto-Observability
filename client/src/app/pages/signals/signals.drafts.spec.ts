import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Router, provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { AlertRule, ProposedRule } from '../../core/models/alert.model';
import { SignalsPageComponent } from './signals';

const rule: AlertRule = {
  id: 'd1', name: 'Payment errors', enabled: true, severity: 'Critical', source: 'Log', filter: "@l = 'Error'",
  comparator: 'GreaterOrEqual', threshold: 50, window: '00:05:00', for: '00:02:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [], groupBy: ['@service'], perGroup: true,
};
const proposed = (id: string, over: Partial<AlertRule> = {}): ProposedRule => ({
  id, profile: 'Support assistant', why: 'Errors doubled <b>last night</b>.', savedAt: new Date(Date.now() - 12 * 60_000).toISOString(),
  rule: { ...rule, id, ...over },
});

/** The rules AI assistants propose, above the rules of the Alerts page: an admin's to open and to reject. */
describe('the drafts from AI on the Alerts page', () => {
  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  function setup(drafts: ProposedRule[], opts: { admin?: boolean; api?: Partial<ApiService> } = {}) {
    const api = {
      getAlerts: () => of([{ ...rule, id: 'r1', name: 'In force' }]),
      getAlertState: () => of([]),
      getProposedRules: vi.fn(() => of(drafts)),
      rejectProposedRule: vi.fn(() => of(undefined as void)),
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(opts.admin ?? true), isManager: signal(true) } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(SignalsPageComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    return { fixture, el, api, cards: () => [...el.querySelectorAll<HTMLElement>('.rule-card.draft')] };
  }
  /** The text of an element, its parts a space apart as the screen sets them apart. */
  const words = (e: Element | null | undefined): string => !e ? '' : (e.children.length ? [...e.childNodes].map(n =>
    n instanceof Element ? words(n) : n instanceof Text ? n.data : '').join(' ') : e.textContent ?? '').replace(/\s+/g, ' ').trim();

  it('says what each watches, who proposes it and why, and that nothing checks it yet', () => {
    const { el, cards } = setup([proposed('d1')]);
    expect(words(el.querySelector('.drafts-hdr'))).toBe('Drafts from AI · 1 Not checked and not sent until an admin approves them.');
    const [card] = cards();
    expect(words(card.querySelector('.rule-top'))).toBe('Critical Payment errors per group Support assistant · 12 min ago');
    expect(words(card.querySelector('.rule-cond'))).toBe("count where @l = 'Error' by @service ≥ 50 window 5m · for 2m");
    // The assistant's words are text, whatever they hold; and a draft has no state to show.
    expect(card.querySelector('.rule-why')!.textContent).toBe('Errors doubled <b>last night</b>.');
    expect(card.querySelector('.rule-state')).toBeNull();
    expect(words(el.querySelector('.rules .rule-name'))).toBe('In force');
  });

  it('shows three, and the rest when asked', () => {
    const { fixture, el, cards } = setup(['a', 'b', 'c', 'd', 'e'].map(id => proposed(id)));
    expect(cards().length).toBe(3);
    const all = el.querySelector<HTMLButtonElement>('.show-all')!;
    expect(words(all)).toBe('Show all 5');
    all.click();
    fixture.detectChanges();
    expect(cards().length).toBe(5);
    expect(el.querySelector('.show-all')).toBeNull();
  });

  it('opens one in the editor', () => {
    const { cards } = setup([proposed('d1')]);
    const go = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    cards()[0].querySelector<HTMLButtonElement>('.btn-secondary')!.click();
    expect(go).toHaveBeenCalledWith(['/signals/drafts', 'd1']);
  });

  it('rejects one only when the admin says so, and reads the list again', () => {
    const { cards, api } = setup([proposed('d1')]);
    const ask = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true);
    const reject = cards()[0].querySelector<HTMLButtonElement>('button[title="Reject"]')!;
    reject.click();
    expect(api.rejectProposedRule).not.toHaveBeenCalled();
    reject.click();
    expect(ask).toHaveBeenLastCalledWith('Reject the draft "Payment errors"? It will be deleted.');
    expect(api.rejectProposedRule).toHaveBeenCalledWith('d1');
    expect(api.getProposedRules).toHaveBeenCalledTimes(2);
  });

  it('says that another admin has decided already, and takes the draft off', () => {
    const list = vi.fn().mockReturnValueOnce(of([proposed('d1')])).mockReturnValue(of([]));
    const gone = { error: 'There is no such draft any more: it has been approved or rejected.' };
    const { fixture, el, cards } = setup([], { api: {
      getProposedRules: list, rejectProposedRule: () => throwError(() => new HttpErrorResponse({ status: 404, error: gone })),
    } });
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    cards()[0].querySelector<HTMLButtonElement>('button[title="Reject"]')!.click();
    fixture.detectChanges();
    expect(words(el.querySelector('.action-error'))).toBe('The draft "Payment errors" could not be rejected: There is no such draft any more: it has been approved or rejected.');
    expect(cards().length).toBe(0);
  });

  it('asks nothing for someone who is not an admin, and shows nothing', () => {
    const { el, api } = setup([proposed('d1')], { admin: false });
    expect(api.getProposedRules).not.toHaveBeenCalled();
    expect(el.querySelector('.drafts')).toBeNull();
  });
});
