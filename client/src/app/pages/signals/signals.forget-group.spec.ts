import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { AlertChannel, AlertGroupState, AlertHistoryEntry, AlertRule, AlertStateSnapshot } from '../../core/models/alert.model';
import { SignalsPageComponent } from './signals';
import { channelsPhrase, forgetNote, forgetRefusal, hasPagerDuty } from './forget-group';

const telegram = { type: 'telegram', botToken: '********', chatId: '1' } as AlertChannel;
const pagerDuty = { type: 'pagerduty', routingKey: '********' } as AlertChannel;

const split: AlertRule = {
  id: 'split', name: 'Errors by service', enabled: true, severity: 'Warning', source: 'Log',
  comparator: 'GreaterOrEqual', threshold: 3, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [telegram, pagerDuty],
  filter: "@l = 'Error'", groupBy: ['@service'], perGroup: true, maxGroups: 20,
};

const payments: AlertGroupState = { id: 'g1', key: ['payments'], label: 'payments', state: 'Firing', value: 5, firingSince: new Date().toISOString() };
const orders: AlertGroupState = { id: 'g2', key: ['orders'], label: 'orders', state: 'Pending', value: 4 };
const ordersOk: AlertGroupState = { ...orders, state: 'Ok', value: 1 };
const quiet: AlertGroupState = { id: 'g3', key: ['search'], label: 'search', state: 'Ok', value: 0 };

function tracking(groups: AlertGroupState[]): AlertStateSnapshot {
  return {
    ruleId: 'split', state: 'Firing', lastValue: 5, evaluatedAt: new Date().toISOString(), groups,
    groupsTotal: groups.length, groupsFiring: groups.filter(g => g.state === 'Firing').length,
    groupsPending: groups.filter(g => g.state === 'Pending').length,
  };
}

/** Lets the page render and run what it put off until after the render (the focus it moves). */
async function settle(f: ComponentFixture<unknown>): Promise<void> {
  f.detectChanges();
  await f.whenStable();
}

/**
 * Forgetting one group (#202): an operator's "x" in the group's row asks under the row what goes
 * out — the rule's next check closes a firing group's incident, with the note — before anything
 * is done; the safe answer, Cancel, holds the focus, and Esc is Cancel too.
 */
describe('forgetting a group', () => {
  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  function setup(opts: { role?: 'admin' | 'manager' | 'viewer'; groups?: AlertGroupState[]; api?: Partial<ApiService>; login?: string | null } = {}) {
    const role = opts.role ?? 'manager';
    const api: Partial<ApiService> = {
      getAlerts: () => of([split]),
      getProposedRules: () => of([]),
      getAlertState: vi.fn(() => of([tracking(opts.groups ?? [payments, orders])])),
      forgetAlertGroup: vi.fn(() => of(undefined as void)),
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        {
          provide: AuthService,
          useValue: { isAdmin: signal(role === 'admin'), isManager: signal(role !== 'viewer'), userName: signal(opts.login === undefined ? 'aigerim' : opts.login) },
        },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(SignalsPageComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const forgetButton = (label: string) => el.querySelector<HTMLButtonElement>(`button[aria-label="Forget ${label}"]`);
    const confirm = () => el.querySelector<HTMLElement>('.forget-confirm');
    const text = (e: Element | null) => (e?.textContent ?? '').replace(/\s+/g, ' ').trim();
    const answer = (label: string) => [...confirm()!.querySelectorAll('button')].find(b => text(b) === label)!;
    return { fixture, page: fixture.componentInstance, el, api, forgetButton, confirm, text, answer };
  }

  it('offers the "x" of a group to an operator, not to a viewer', () => {
    const manager = setup();
    expect(manager.forgetButton('payments')).not.toBeNull();
    expect(manager.forgetButton('orders')).not.toBeNull();
    expect(manager.forgetButton('payments')!.getAttribute('title')).toBe('Forget payments');
    TestBed.resetTestingModule();

    const viewer = setup({ role: 'viewer' });
    expect(viewer.forgetButton('payments')).toBeNull();
  });

  it('asks under the row what the forget of a firing group sends, with Cancel under the keyboard', async () => {
    const { fixture, forgetButton, confirm, text, api } = setup();
    forgetButton('payments')!.click();
    await settle(fixture);

    const dialog = confirm()!;
    expect(dialog.getAttribute('role')).toBe('alertdialog');
    expect(text(document.getElementById(dialog.getAttribute('aria-labelledby')!))).toBe('Forget the group payments?');
    const said = text(document.getElementById(dialog.getAttribute('aria-describedby')!));
    expect(said).toContain('Its incident is resolved at the rule\'s next check — in the history and at the rule\'s channels, Telegram and PagerDuty, with the note group forgotten by aigerim.');
    expect(said).toContain('PagerDuty closes the incident it opened for this group.');
    expect(said).toContain('The rule stops tracking it: 1 group tracked of 20.');
    expect(said).toContain('If payments shows up in a later read, it is tracked again as a new group');
    // The confirm stands right under the row it was asked on.
    expect(dialog.closest('.fc-row')!.previousElementSibling!.contains(forgetButton('payments'))).toBe(true);
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel');
    expect(forgetButton('payments')!.getAttribute('aria-expanded')).toBe('true');
    expect(api.forgetAlertGroup).not.toHaveBeenCalled();
  });

  it('says that the forget of a pending group sends nothing', async () => {
    const { fixture, forgetButton, confirm, text } = setup();
    forgetButton('orders')!.click();
    await settle(fixture);
    const said = text(confirm());
    expect(said).toContain('Nothing is sent: a pending group has nothing open at the receivers.');
    expect(said).not.toContain('resolved at the rule\'s next check');
  });

  it('closes on Esc and on Cancel, forgets nothing, and gives the focus back to the "x"', async () => {
    const { fixture, forgetButton, confirm, answer, api } = setup();
    forgetButton('payments')!.click();
    await settle(fixture);
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle(fixture);
    expect(confirm()).toBeNull();
    expect(document.activeElement).toBe(forgetButton('payments'));

    forgetButton('payments')!.click();
    await settle(fixture);
    answer('Cancel').click();
    await settle(fixture);
    expect(confirm()).toBeNull();
    expect(document.activeElement).toBe(forgetButton('payments'));
    expect(api.forgetAlertGroup).not.toHaveBeenCalled();
  });

  it('forgets the group on "Forget group", reads the state again, and keeps the list open with the focus on its count', async () => {
    // The rule's one firing group forgotten: nothing in the list fires or waits after it.
    const { fixture, el, forgetButton, confirm, answer, api } = setup({
      api: { getAlertState: vi.fn().mockReturnValueOnce(of([tracking([payments, ordersOk])])).mockReturnValue(of([tracking([ordersOk])])) },
    });
    forgetButton('payments')!.click();
    await settle(fixture);
    answer('Forget group').click();
    await settle(fixture);

    expect(api.forgetAlertGroup).toHaveBeenCalledWith('split', 'g1');
    expect(api.getAlertState).toHaveBeenCalledTimes(2);
    expect(confirm()).toBeNull();
    expect(forgetButton('payments')).toBeNull();
    expect(forgetButton('orders')).not.toBeNull();   // the list open all the same
    expect(el.querySelector('button[title="Fold the groups"]')!.getAttribute('aria-expanded')).toBe('true');
    expect(document.activeElement).toBe(el.querySelector('#groups-note-split'));
  });

  it('moves the focus to the rule\'s card when the rule\'s last group is forgotten and its count goes with it', async () => {
    const { fixture, el, forgetButton, answer } = setup({
      groups: [payments],
      api: { getAlertState: vi.fn().mockReturnValueOnce(of([tracking([payments])])).mockReturnValue(of([tracking([])])) },
    });
    forgetButton('payments')!.click();
    await settle(fixture);
    answer('Forget group').click();
    await settle(fixture);

    expect(el.querySelector('#groups-note-split')).toBeNull();
    expect(document.activeElement).toBe(el.querySelector('#rule-card-split'));
  });

  it('closes the confirm of a group the rule no longer shows at the next read, and keeps the focus on the rule', async () => {
    // Gone on its own: nothing in the list fires or waits after it.
    const { fixture, page, el, forgetButton, confirm, api } = setup({
      api: { getAlertState: vi.fn().mockReturnValueOnce(of([tracking([payments, ordersOk])])).mockReturnValue(of([tracking([ordersOk])])) },
    });
    forgetButton('payments')!.click();
    await settle(fixture);
    expect(confirm()).not.toBeNull();

    (page as unknown as { refreshState(): void }).refreshState();   // the page's read every 15 s
    await settle(fixture);
    expect(confirm()).toBeNull();
    expect(forgetButton('payments')).toBeNull();
    expect(document.activeElement).toBe(el.querySelector('#groups-note-split'));
    expect(api.forgetAlertGroup).not.toHaveBeenCalled();

    // The group back at a later read: tracked again, its confirm not open again on its own.
    (api.getAlertState as ReturnType<typeof vi.fn>).mockReturnValue(of([tracking([payments, ordersOk])]));
    (page as unknown as { refreshState(): void }).refreshState();
    await settle(fixture);
    expect(forgetButton('payments')).not.toBeNull();
    expect(confirm()).toBeNull();
  });

  it('keeps the list open under the confirm when a read finds nothing firing or waiting any more, and after it', async () => {
    const { fixture, page, el, forgetButton, confirm, text, answer, api } = setup({ groups: [orders, quiet] });   // open: orders waits
    forgetButton('orders')!.click();
    await settle(fixture);
    (api.getAlertState as ReturnType<typeof vi.fn>).mockReturnValue(of([tracking([ordersOk, quiet])]));   // orders back to normal
    (page as unknown as { refreshState(): void }).refreshState();
    await settle(fixture);

    expect(el.querySelector('.groups')).not.toBeNull();
    expect(text(confirm())).toContain('Nothing is sent: a quiet group has nothing open at the receivers.');
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel');

    answer('Cancel').click();
    await settle(fixture);
    expect(el.querySelector('.groups')).not.toBeNull();
    expect(document.activeElement).toBe(forgetButton('orders'));
  });

  it('closes the confirm with the list when the user folds it, and does not open it again with the list', async () => {
    const { fixture, el, forgetButton, confirm } = setup();
    forgetButton('payments')!.click();
    await settle(fixture);
    el.querySelector<HTMLButtonElement>('button[title="Fold the groups"]')!.click();
    await settle(fixture);
    expect(el.querySelector('.groups')).toBeNull();
    expect(confirm()).toBeNull();

    el.querySelector<HTMLButtonElement>('button[title="Show the groups"]')!.click();
    await settle(fixture);
    expect(forgetButton('payments')).not.toBeNull();
    expect(confirm()).toBeNull();
  });

  it('leaves the confirm open, and its focus, while the group is still shown', async () => {
    const { fixture, page, forgetButton, confirm } = setup();
    forgetButton('payments')!.click();
    await settle(fixture);
    (page as unknown as { refreshState(): void }).refreshState();
    await settle(fixture);
    expect(confirm()).not.toBeNull();
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel');
  });

  it('says a refusal in the list: a group no longer tracked, or the server\'s own sentence', async () => {
    const notTracked = setup({ api: { forgetAlertGroup: () => throwError(() => new HttpErrorResponse({ status: 404 })) } });
    notTracked.forgetButton('payments')!.click();
    await settle(notTracked.fixture);
    notTracked.answer('Forget group').click();
    await settle(notTracked.fixture);
    expect(notTracked.text(notTracked.el.querySelector('.action-error')))
      .toBe('"payments" could not be forgotten: that group is not tracked any more.');
    TestBed.resetTestingModule();

    const refused = setup({
      api: {
        forgetAlertGroup: () => throwError(() => new HttpErrorResponse({
          status: 403, error: { error: 'Naming one group of a rule takes the permission to view the rule\'s source.' },
        })),
      },
    });
    refused.forgetButton('payments')!.click();
    await settle(refused.fixture);
    refused.answer('Forget group').click();
    await settle(refused.fixture);
    expect(refused.text(refused.el.querySelector('.action-error')))
      .toBe('"payments" could not be forgotten: Naming one group of a rule takes the permission to view the rule\'s source.');
  });

  it('shows in the history why an operator\'s act closed something', async () => {
    const entries: AlertHistoryEntry[] = [
      { ruleId: 'split', ruleName: 'Errors by service', severity: 'Warning', state: 'Ok', value: 5, threshold: 3, at: new Date().toISOString(), groupId: 'g1', group: 'payments', note: 'group forgotten by aigerim' },
      { ruleId: 'split', ruleName: 'Errors by service', severity: 'Warning', state: 'Ok', value: 1, threshold: 3, at: new Date().toISOString(), groupId: 'g2', group: 'orders', note: null },
    ];
    const { fixture, page, el, text } = setup({ api: { getAlertHistory: () => of(entries) } });
    page.setTab('history');
    await settle(fixture);
    const rows = [...el.querySelectorAll('.hist-row')];
    expect(text(rows[0].querySelector('.hist-note'))).toBe('group forgotten by aigerim');
    expect(rows[1].querySelector('.hist-note')).toBeNull();
  });
});

describe('the words of a forget', () => {
  it('names the kinds of the rule\'s channels once each, in the rule\'s order', () => {
    expect(channelsPhrase([])).toBeNull();
    expect(channelsPhrase(undefined)).toBeNull();
    expect(channelsPhrase([telegram])).toBe('the rule\'s channel, Telegram');
    expect(channelsPhrase([telegram, telegram])).toBe('the rule\'s channels, Telegram');
    expect(channelsPhrase([telegram, pagerDuty, { type: 'smtp' } as AlertChannel])).toBe('the rule\'s channels, Telegram, PagerDuty and Email');
    expect(hasPagerDuty([telegram])).toBe(false);
    expect(hasPagerDuty([telegram, pagerDuty])).toBe(true);
  });

  it('writes the note as the server will, with the login it knows', () => {
    expect(forgetNote('aigerim')).toBe('group forgotten by aigerim');
    expect(forgetNote(null)).toBe('group forgotten by …');
  });

  it('says why a forget was refused', () => {
    expect(forgetRefusal(new HttpErrorResponse({ status: 404 }))).toBe('that group is not tracked any more');
    expect(forgetRefusal(new HttpErrorResponse({ status: 403, error: { error: 'No.' } }))).toBe('No.');
    expect(forgetRefusal(new HttpErrorResponse({ status: 0 }))).toBe('the server did not answer');
  });
});
